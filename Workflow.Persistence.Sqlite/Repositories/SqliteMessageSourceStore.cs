// <copyright file="SqliteMessageSourceStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Repositories;

using System.Globalization;
using System.Text.Json;
using LinqToDB;
using LinqToDB.Async;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Sqlite.Data;
using Workflow.Persistence.Sqlite.Data.Entities;

/// <summary>SQLite <see cref="IMessageSourceStore"/>.</summary>
public sealed class SqliteMessageSourceStore : IMessageSourceStore
{
    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="SqliteMessageSourceStore"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    public SqliteMessageSourceStore(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public async Task<MessageSource?> GetAsync(string id, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.MessageSources.FirstOrDefaultAsync(t => t.Id == id, token: ct).ConfigureAwait(false) is { } found ? ToSource(found) : null;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MessageSource>> ListAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return (await db.MessageSources.OrderBy(t => t.Id).ToListAsync(token: ct).ConfigureAwait(false)).Select(ToSource).ToList();
    }

    /// <inheritdoc/>
    public async Task<bool> SaveAsync(MessageSource source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        return await ChangeAsync(db, source, ct).ConfigureAwait(false) > 0
            || await AddAsync(db, source, ct).ConfigureAwait(false) > 0
            || await ChangeAsync(db, source, ct).ConfigureAwait(false) > 0; // somebody else added it meanwhile
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteAsync(string id, bool fromSettings, CancellationToken ct = default)
    {
        var settings = fromSettings ? 1 : 0;
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (await db.MessageSources.Where(t => t.Id == id && t.FromSettings == settings).DeleteAsync(token: ct).ConfigureAwait(false) == 0)
        {
            return false;
        }

        await db.SourceMessages.Where(m => m.Source == id).DeleteAsync(token: ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc/>
    public async Task KeepAsync(SourceMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (message.MessageId is { } sent)
        {
            await db.SourceMessages.Where(m => m.Source == message.Source && m.MessageId == sent).DeleteAsync(token: ct).ConfigureAwait(false);
        }

        await db.InsertAsync(
            new SourceMessageEntity
            {
                Id = message.Id.ToString(),
                Source = message.Source,
                MessageId = message.MessageId,
                ReceivedAt = Text(message.ReceivedAt),
                Outcome = message.Outcome,
                Detail = message.Detail,
                Message = message.Message,
            },
            token: ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task ForgetAsync(string source, int keep, DateTimeOffset before, CancellationToken ct = default)
    {
        var oldest = Text(before);
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        await db.SourceMessages.Where(m => m.Source == source && string.Compare(m.ReceivedAt, oldest, StringComparison.Ordinal) < 0).DeleteAsync(token: ct).ConfigureAwait(false);
        var last = await db.SourceMessages
            .Where(m => m.Source == source && m.Outcome != MessageOutcomes.SetAside)
            .OrderByDescending(m => m.ReceivedAt)
            .Skip(keep - 1)
            .Take(1)
            .Select(m => m.ReceivedAt)
            .ToListAsync(token: ct)
            .ConfigureAwait(false);
        if (last.Count == 1)
        {
            var kept = last[0];
            await db.SourceMessages
                .Where(m => m.Source == source && m.Outcome != MessageOutcomes.SetAside && string.Compare(m.ReceivedAt, kept, StringComparison.Ordinal) < 0)
                .DeleteAsync(token: ct)
                .ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public async Task<PagedResult<SourceMessage>> ListMessagesAsync(string source, bool onlySetAside, Pagination pagination, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pagination);
        await using var db = _factory.Create();
        var query = db.SourceMessages.Where(m => m.Source == source);
        if (onlySetAside)
        {
            query = query.Where(m => m.Outcome == MessageOutcomes.SetAside);
        }

        var total = await query.CountAsync(token: ct).ConfigureAwait(false);
        var rows = await query
            .OrderByDescending(m => m.ReceivedAt)
            .ThenBy(m => m.Id)
            .Skip(pagination.Skip)
            .Take(pagination.PageSize)
            .ToListAsync(token: ct)
            .ConfigureAwait(false);
        return new PagedResult<SourceMessage>(rows.Select(ToMessage).ToList(), total, pagination.Page, pagination.PageSize);
    }

    /// <inheritdoc/>
    public async Task<SourceMessage?> GetMessageAsync(string source, Guid id, CancellationToken ct = default)
    {
        var key = id.ToString();
        await using var db = _factory.Create();
        return await db.SourceMessages.FirstOrDefaultAsync(m => m.Id == key && m.Source == source, token: ct).ConfigureAwait(false) is { } found ? ToMessage(found) : null;
    }

    /// <inheritdoc/>
    public async Task<SourceMessage?> FindMessageAsync(string source, string messageId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.SourceMessages.FirstOrDefaultAsync(m => m.Source == source && m.MessageId == messageId, token: ct).ConfigureAwait(false) is { } found ? ToMessage(found) : null;
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteMessageAsync(string source, Guid id, CancellationToken ct = default)
    {
        var key = id.ToString();
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        return await db.SourceMessages.Where(m => m.Id == key && m.Source == source).DeleteAsync(token: ct).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, int>> CountSetAsideAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var counts = await db.SourceMessages
            .Where(m => m.Outcome == MessageOutcomes.SetAside)
            .GroupBy(m => m.Source)
            .Select(g => new { Source = g.Key, Count = g.Count() })
            .ToListAsync(token: ct)
            .ConfigureAwait(false);
        return counts.ToDictionary(c => c.Source, c => c.Count, StringComparer.Ordinal);
    }

    private static MessageSource ToSource(MessageSourceEntity t) => new(
        t.Id, t.Kind, t.Settings, t.Enabled == 1, t.Workflows is null ? null : JsonSerializer.Deserialize<Guid[]>(t.Workflows), t.FromSettings == 1);

    private static SourceMessage ToMessage(SourceMessageEntity m) => new(
        Guid.Parse(m.Id), m.Source, m.MessageId, DateTimeOffset.Parse(m.ReceivedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind), m.Outcome, m.Detail, m.Message);

    // 0: there is none, or the settings have it and this one isn't from there.
    private static Task<int> ChangeAsync(WorkflowDataConnection db, MessageSource source, CancellationToken ct)
    {
        var enabled = source.Enabled ? 1 : 0;
        var fromSettings = source.FromSettings ? 1 : 0;
        var workflows = source.Workflows is null ? null : JsonSerializer.Serialize(source.Workflows);
        return db.MessageSources
            .Where(t => t.Id == source.Id && (t.FromSettings == 0 || fromSettings == 1))
            .Set(t => t.Kind, source.Kind)
            .Set(t => t.Settings, source.Settings)
            .Set(t => t.Enabled, enabled)
            .Set(t => t.Workflows, workflows)
            .Set(t => t.FromSettings, fromSettings)
            .UpdateAsync(token: ct);
    }

    private static Task<int> AddAsync(WorkflowDataConnection db, MessageSource source, CancellationToken ct)
    {
        var enabled = source.Enabled ? 1 : 0;
        var fromSettings = source.FromSettings ? 1 : 0;
        var workflows = source.Workflows is null ? null : JsonSerializer.Serialize(source.Workflows);
        return db.MessageSources.InsertOrUpdateAsync(
            () => new MessageSourceEntity { Id = source.Id, Kind = source.Kind, Settings = source.Settings, Enabled = enabled, Workflows = workflows, FromSettings = fromSettings },
            null,
            ct); // without an update: ON CONFLICT DO NOTHING
    }

    private static string Text(DateTimeOffset time) => time.ToUniversalTime().ToString("O");
}
