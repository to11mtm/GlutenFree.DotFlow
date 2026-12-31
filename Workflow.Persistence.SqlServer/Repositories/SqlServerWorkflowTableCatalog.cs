// <copyright file="SqlServerWorkflowTableCatalog.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Repositories;

using System.Text.Json;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Data;
using Workflow.Modules.Database.Abstractions;
using Workflow.Persistence.SqlServer.Data;
using Workflow.Persistence.SqlServer.Data.Entities;

/// <summary>
/// SQL Server <see cref="IWorkflowTableCatalog"/>, shared by every node on the same database.
/// </summary>
/// <remarks>
/// Nothing is cached, so a table that was imported, edited or removed on one node is seen by the others
/// at once. Connection ids and table names are case-insensitive.
/// </remarks>
public sealed class SqlServerWorkflowTableCatalog : IWorkflowTableCatalog
{
    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="SqlServerWorkflowTableCatalog"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    public SqlServerWorkflowTableCatalog(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<WorkflowTableMetadata>> ListAsync(string connectionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        var connectionKey = KeyText.IgnoringCase(connectionId);

        return await _factory.RunAsync(
            async db =>
            {
                var rows = await db.TableCatalog
                    .Where(t => t.ConnectionKey == connectionKey).ToListAsync(token: ct).ConfigureAwait(false);

                // Sorted here, so that the order doesn't depend on the database's collation.
                return rows
                    .Select(row => new WorkflowTableMetadata(
                        ConnectionId: row.ConnectionId,
                        TableName: row.TableName,
                        Schema: row.SchemaName,
                        Columns: row.Columns is null ? null : JsonSerializer.Deserialize<List<WorkflowColumnMetadata>>(row.Columns),
                        ClrTypeName: row.ClrTypeName,
                        AssemblyName: row.AssemblyName))
                    .OrderBy(t => t.TableName, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task UpsertAsync(WorkflowTableMetadata table, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(table.ConnectionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(table.TableName);

        KeyText.Require(table.ConnectionId, "connection id");
        KeyText.Require(table.TableName, "table name");

        var connectionKey = KeyText.IgnoringCase(table.ConnectionId);
        var tableKey = KeyText.IgnoringCase(table.TableName);
        var columns = table.Columns is null ? null : JsonSerializer.Serialize(table.Columns);
        await _factory.RunAsync(
            db => db.TableCatalog
                .Merge(MergeHint.OneAtATime)
                .Using(db.SelectQuery(() => new TableCatalogEntity
                {
                    ConnectionKey = connectionKey,
                    TableKey = tableKey,
                    ConnectionId = table.ConnectionId,
                    TableName = table.TableName,
                    SchemaName = table.Schema,
                    Columns = columns,
                    ClrTypeName = table.ClrTypeName,
                    AssemblyName = table.AssemblyName,
                }))
                .OnTargetKey()
                .InsertWhenNotMatched()
                .UpdateWhenMatched()
                .MergeAsync(ct),
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> RemoveAsync(string connectionId, string tableName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        var connectionKey = KeyText.IgnoringCase(connectionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        var tableKey = KeyText.IgnoringCase(tableName);

        return await _factory.RunAsync(
            async db =>
            {
                return await db.TableCatalog
                    .Where(t => t.ConnectionKey == connectionKey
                        && t.TableKey == tableKey)
                    .DeleteAsync(token: ct)
                    .ConfigureAwait(false) > 0;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<int> RemoveConnectionAsync(string connectionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        var connectionKey = KeyText.IgnoringCase(connectionId);

        return await _factory.RunAsync(
            db => db.TableCatalog
                .Where(t => t.ConnectionKey == connectionKey)
                .DeleteAsync(token: ct),
            ct).ConfigureAwait(false);
    }
}
