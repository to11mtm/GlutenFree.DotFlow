// <copyright file="SqliteMessageConnectionStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Repositories;

using System.Text.Json;
using LinqToDB;
using LinqToDB.Async;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Sqlite.Data;
using Workflow.Persistence.Sqlite.Data.Entities;

/// <summary>SQLite <see cref="IMessageConnectionStore"/>.</summary>
public sealed class SqliteMessageConnectionStore : IMessageConnectionStore
{
    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="SqliteMessageConnectionStore"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    public SqliteMessageConnectionStore(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public async Task<MessageConnection?> GetAsync(string id, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.MessageConnections.FirstOrDefaultAsync(c => c.Id == id, token: ct).ConfigureAwait(false) is { } found ? ToConnection(found) : null;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MessageConnection>> ListAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return (await db.MessageConnections.OrderBy(c => c.Id).ToListAsync(token: ct).ConfigureAwait(false)).Select(ToConnection).ToList();
    }

    /// <inheritdoc/>
    public async Task<bool> SaveAsync(MessageConnection connection, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        return await ChangeAsync(db, connection, ct).ConfigureAwait(false) > 0
            || await AddAsync(db, connection, ct).ConfigureAwait(false) > 0
            || await ChangeAsync(db, connection, ct).ConfigureAwait(false) > 0; // somebody else added it meanwhile
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteAsync(string id, bool fromSettings, CancellationToken ct = default)
    {
        var settings = fromSettings ? 1 : 0;
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        return await db.MessageConnections.Where(c => c.Id == id && c.FromSettings == settings).DeleteAsync(token: ct).ConfigureAwait(false) > 0;
    }

    private static MessageConnection ToConnection(MessageConnectionEntity c) => new(
        c.Id, c.Kind, c.Settings, c.FromSettings == 1, c.Workflows is null ? null : JsonSerializer.Deserialize<Guid[]>(c.Workflows));

    // 0: there is none, or the settings have it and this one isn't from there.
    private static Task<int> ChangeAsync(WorkflowDataConnection db, MessageConnection connection, CancellationToken ct)
    {
        var fromSettings = connection.FromSettings ? 1 : 0;
        var workflows = connection.Workflows is null ? null : JsonSerializer.Serialize(connection.Workflows);
        return db.MessageConnections
            .Where(c => c.Id == connection.Id && (c.FromSettings == 0 || fromSettings == 1))
            .Set(c => c.Kind, connection.Kind)
            .Set(c => c.Settings, connection.Settings)
            .Set(c => c.FromSettings, fromSettings)
            .Set(c => c.Workflows, workflows)
            .UpdateAsync(token: ct);
    }

    private static Task<int> AddAsync(WorkflowDataConnection db, MessageConnection connection, CancellationToken ct)
    {
        var fromSettings = connection.FromSettings ? 1 : 0;
        var workflows = connection.Workflows is null ? null : JsonSerializer.Serialize(connection.Workflows);
        return db.MessageConnections.InsertOrUpdateAsync(
            () => new MessageConnectionEntity { Id = connection.Id, Kind = connection.Kind, Settings = connection.Settings, FromSettings = fromSettings, Workflows = workflows },
            null,
            ct); // without an update: ON CONFLICT DO NOTHING
    }
}
