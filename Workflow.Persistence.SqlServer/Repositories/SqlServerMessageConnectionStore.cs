// <copyright file="SqlServerMessageConnectionStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Repositories;

using System.Text.Json;
using LinqToDB;
using LinqToDB.Async;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.SqlServer.Data;
using Workflow.Persistence.SqlServer.Data.Entities;

/// <summary>SQL Server <see cref="IMessageConnectionStore"/>.</summary>
public sealed class SqlServerMessageConnectionStore : IMessageConnectionStore
{
    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="SqlServerMessageConnectionStore"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    public SqlServerMessageConnectionStore(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public async Task<MessageConnection?> GetAsync(string id, CancellationToken ct = default)
        => KeyText.IsPossible(id)
            ? await _factory.RunAsync<MessageConnection?>(
                async db => await db.MessageConnections.FirstOrDefaultAsync(c => c.Id == id, token: ct).ConfigureAwait(false) is { } found ? ToConnection(found) : null,
                ct).ConfigureAwait(false)
            : null;

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MessageConnection>> ListAsync(CancellationToken ct = default)
        => await _factory.RunAsync<IReadOnlyList<MessageConnection>>(
            async db => (await db.MessageConnections.OrderBy(c => c.Id).ToListAsync(token: ct).ConfigureAwait(false)).Select(ToConnection).ToList(),
            ct).ConfigureAwait(false);

    /// <inheritdoc/>
    public async Task<bool> SaveAsync(MessageConnection connection, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        KeyText.Require(connection.Id, "message connection");
        return await _factory.RunAsync<bool>(
            async db => await ChangeAsync(db, connection, ct).ConfigureAwait(false) > 0
                || await AddAsync(db, connection, ct).ConfigureAwait(false) > 0
                || await ChangeAsync(db, connection, ct).ConfigureAwait(false) > 0, // somebody else added it meanwhile
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteAsync(string id, bool fromSettings, CancellationToken ct = default)
        => KeyText.IsPossible(id)
            && await _factory.RunAsync<bool>(
                async db => await db.MessageConnections.Where(c => c.Id == id && c.FromSettings == fromSettings).DeleteAsync(token: ct).ConfigureAwait(false) > 0,
                ct).ConfigureAwait(false);

    private static MessageConnection ToConnection(MessageConnectionEntity c) => new(
        c.Id, c.Kind, c.Settings, c.FromSettings, c.Workflows is null ? null : JsonSerializer.Deserialize<Guid[]>(c.Workflows));

    // 0: there is none, or the settings have it and this one isn't from there.
    private static Task<int> ChangeAsync(WorkflowDataConnection db, MessageConnection connection, CancellationToken ct)
    {
        var fromSettings = connection.FromSettings;
        var workflows = connection.Workflows is null ? null : JsonSerializer.Serialize(connection.Workflows);
        return db.MessageConnections
            .Where(c => c.Id == connection.Id && (!c.FromSettings || fromSettings))
            .Set(c => c.Kind, connection.Kind)
            .Set(c => c.Settings, connection.Settings)
            .Set(c => c.FromSettings, fromSettings)
            .Set(c => c.Workflows, workflows)
            .UpdateAsync(token: ct);
    }

    private static Task<int> AddAsync(WorkflowDataConnection db, MessageConnection connection, CancellationToken ct)
    {
        var fromSettings = connection.FromSettings;
        var workflows = connection.Workflows is null ? null : JsonSerializer.Serialize(connection.Workflows);
        return db.MessageConnections
            .Merge(MergeHint.OneAtATime)
            .Using(db.SelectQuery(() => new MessageConnectionEntity { Id = connection.Id, Kind = connection.Kind, Settings = connection.Settings, FromSettings = fromSettings, Workflows = workflows }))
            .OnTargetKey()
            .InsertWhenNotMatched()
            .MergeAsync(ct);
    }
}
