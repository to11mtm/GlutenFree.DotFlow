// <copyright file="SqlServerMessageSourceStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Repositories;

using System.Text.Json;
using LinqToDB;
using LinqToDB.Async;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.SqlServer.Data;
using Workflow.Persistence.SqlServer.Data.Entities;

/// <summary>SQL Server <see cref="IMessageSourceStore"/>.</summary>
public sealed class SqlServerMessageSourceStore : IMessageSourceStore
{
    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="SqlServerMessageSourceStore"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    public SqlServerMessageSourceStore(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public async Task<MessageSource?> GetAsync(string id, CancellationToken ct = default)
    {
        if (!KeyText.IsPossible(id))
        {
            return null;
        }

        return await _factory.RunAsync<MessageSource?>(
            async db =>
            {
                return await db.MessageSources.FirstOrDefaultAsync(t => t.Id == id, token: ct).ConfigureAwait(false) is { } found ? ToSource(found) : null;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MessageSource>> ListAsync(CancellationToken ct = default)
    {
        return await _factory.RunAsync<IReadOnlyList<MessageSource>>(
            async db =>
            {
                return (await db.MessageSources.OrderBy(t => t.Id).ToListAsync(token: ct).ConfigureAwait(false)).Select(ToSource).ToList();
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> SaveAsync(MessageSource source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        KeyText.Require(source.Id, "message source");

        return await _factory.RunAsync<bool>(
            async db =>
            {
                return await ChangeAsync(db, source, ct).ConfigureAwait(false) > 0
                    || await AddAsync(db, source, ct).ConfigureAwait(false) > 0
                    || await ChangeAsync(db, source, ct).ConfigureAwait(false) > 0; // somebody else added it meanwhile
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteAsync(string id, bool fromSettings, CancellationToken ct = default)
    {
        if (!KeyText.IsPossible(id))
        {
            return false;
        }

        var settings = fromSettings;
        return await _factory.RunAsync<bool>(
            async db =>
            {
                await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
                if (await db.MessageSources.Where(t => t.Id == id && t.FromSettings == settings).DeleteAsync(token: ct).ConfigureAwait(false) == 0)
                {
                    return false;
                }

                await db.SourceMessages.Where(m => m.Source == id).DeleteAsync(token: ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return true;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task KeepAsync(SourceMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        await _factory.RunAsync(
            async db =>
            {
                await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
                if (message.MessageId is { } sent)
                {
                    await db.SourceMessages.Where(m => m.Source == message.Source && m.MessageId == sent).DeleteAsync(token: ct).ConfigureAwait(false);
                }

                await db.InsertAsync(
                    new SourceMessageEntity
                    {
                        Id = message.Id,
                        Source = message.Source,
                        MessageId = message.MessageId,
                        ReceivedAt = message.ReceivedAt.ToUniversalTime(),
                        Outcome = message.Outcome,
                        Detail = message.Detail,
                        Message = message.Message,
                    },
                    token: ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task ForgetAsync(string source, int keep, DateTimeOffset before, CancellationToken ct = default)
    {
        var oldest = before.ToUniversalTime();
        await _factory.RunAsync(
            async db =>
            {
                await db.SourceMessages.Where(m => m.Source == source && m.ReceivedAt < oldest).DeleteAsync(token: ct).ConfigureAwait(false);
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
                        .Where(m => m.Source == source && m.Outcome != MessageOutcomes.SetAside && m.ReceivedAt < kept)
                        .DeleteAsync(token: ct)
                        .ConfigureAwait(false);
                }
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<PagedResult<SourceMessage>> ListMessagesAsync(string source, bool onlySetAside, Pagination pagination, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pagination);
        return await _factory.RunAsync<PagedResult<SourceMessage>>(
            async db =>
            {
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
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<SourceMessage?> GetMessageAsync(string source, Guid id, CancellationToken ct = default)
    {
        var key = id;
        return await _factory.RunAsync<SourceMessage?>(
            async db =>
            {
                return await db.SourceMessages.FirstOrDefaultAsync(m => m.Id == key && m.Source == source, token: ct).ConfigureAwait(false) is { } found ? ToMessage(found) : null;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<SourceMessage?> FindMessageAsync(string source, string messageId, CancellationToken ct = default)
    {
        return await _factory.RunAsync<SourceMessage?>(
            async db => await db.SourceMessages.FirstOrDefaultAsync(m => m.Source == source && m.MessageId == messageId, token: ct).ConfigureAwait(false) is { } found ? ToMessage(found) : null,
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteMessageAsync(string source, Guid id, CancellationToken ct = default)
    {
        var key = id;
        return await _factory.RunAsync<bool>(
            async db =>
            {
                return await db.SourceMessages.Where(m => m.Id == key && m.Source == source).DeleteAsync(token: ct).ConfigureAwait(false) > 0;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, int>> CountSetAsideAsync(CancellationToken ct = default)
    {
        return await _factory.RunAsync<IReadOnlyDictionary<string, int>>(
            async db =>
            {
                var counts = await db.SourceMessages
                    .Where(m => m.Outcome == MessageOutcomes.SetAside)
                    .GroupBy(m => m.Source)
                    .Select(g => new { Source = g.Key, Count = g.Count() })
                    .ToListAsync(token: ct)
                    .ConfigureAwait(false);
                return counts.ToDictionary(c => c.Source, c => c.Count, StringComparer.Ordinal);
            },
            ct).ConfigureAwait(false);
    }

    private static MessageSource ToSource(MessageSourceEntity t) => new(
        t.Id, t.Kind, t.Settings, t.Enabled, t.Workflows is null ? null : JsonSerializer.Deserialize<Guid[]>(t.Workflows), t.FromSettings);

    private static SourceMessage ToMessage(SourceMessageEntity m) => new(
        m.Id, m.Source, m.MessageId, m.ReceivedAt, m.Outcome, m.Detail, m.Message);

    // 0: there is none, or the settings have it and this one isn't from there.
    private static Task<int> ChangeAsync(WorkflowDataConnection db, MessageSource source, CancellationToken ct)
    {
        var enabled = source.Enabled;
        var fromSettings = source.FromSettings;
        var workflows = source.Workflows is null ? null : JsonSerializer.Serialize(source.Workflows);
        return db.MessageSources
            .Where(t => t.Id == source.Id && (!t.FromSettings || fromSettings))
            .Set(t => t.Kind, source.Kind)
            .Set(t => t.Settings, source.Settings)
            .Set(t => t.Enabled, enabled)
            .Set(t => t.Workflows, workflows)
            .Set(t => t.FromSettings, fromSettings)
            .UpdateAsync(token: ct);
    }

    private static Task<int> AddAsync(WorkflowDataConnection db, MessageSource source, CancellationToken ct)
    {
        var enabled = source.Enabled;
        var fromSettings = source.FromSettings;
        var workflows = source.Workflows is null ? null : JsonSerializer.Serialize(source.Workflows);
        return db.MessageSources
            .Merge(MergeHint.OneAtATime)
            .Using(db.SelectQuery(() => new MessageSourceEntity { Id = source.Id, Kind = source.Kind, Settings = source.Settings, Enabled = enabled, Workflows = workflows, FromSettings = fromSettings }))
            .OnTargetKey()
            .InsertWhenNotMatched()
            .MergeAsync(ct);
    }
}
