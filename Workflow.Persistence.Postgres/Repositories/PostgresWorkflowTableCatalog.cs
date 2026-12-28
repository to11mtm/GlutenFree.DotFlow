// <copyright file="PostgresWorkflowTableCatalog.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Repositories;

using System.Text.Json;
using LinqToDB;
using LinqToDB.Async;
using Workflow.Modules.Database.Abstractions;
using Workflow.Persistence.Postgres.Data;
using Workflow.Persistence.Postgres.Data.Entities;

/// <summary>
/// Postgres <see cref="IWorkflowTableCatalog"/>, shared by every node on the same database.
/// </summary>
/// <remarks>
/// Nothing is cached, so a table that was imported, edited or removed on one node is seen by the others
/// at once. Connection ids and table names are case-insensitive.
/// </remarks>
public sealed class PostgresWorkflowTableCatalog : IWorkflowTableCatalog
{
    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="PostgresWorkflowTableCatalog"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    public PostgresWorkflowTableCatalog(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<WorkflowTableMetadata>> ListAsync(string connectionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);

        await using var db = _factory.Create();
        var rows = await db.TableCatalog
            .Where(t => PostgresFunctions.EqualIgnoringCase(t.ConnectionId, connectionId)).ToListAsync(token: ct).ConfigureAwait(false);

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
    }

    /// <inheritdoc/>
    public async Task UpsertAsync(WorkflowTableMetadata table, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(table.ConnectionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(table.TableName);

        var row = new TableCatalogEntity
        {
            ConnectionId = table.ConnectionId,
            TableName = table.TableName,
            SchemaName = table.Schema,
            Columns = table.Columns is null ? null : JsonSerializer.Serialize(table.Columns),
            ClrTypeName = table.ClrTypeName,
            AssemblyName = table.AssemblyName,
        };
        await using var db = _factory.Create();
        await UniqueIndex.UpdateOrInsertAsync(
            () => db.TableCatalog
                .Where(t => PostgresFunctions.EqualIgnoringCase(t.ConnectionId, row.ConnectionId)
                    && PostgresFunctions.EqualIgnoringCase(t.TableName, row.TableName))
                .Set(t => t.ConnectionId, row.ConnectionId)
                .Set(t => t.TableName, row.TableName)
                .Set(t => t.SchemaName, row.SchemaName)
                .Set(t => t.Columns, row.Columns)
                .Set(t => t.ClrTypeName, row.ClrTypeName)
                .Set(t => t.AssemblyName, row.AssemblyName)
                .UpdateAsync(token: ct),
            () => db.InsertAsync(row, token: ct)).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> RemoveAsync(string connectionId, string tableName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        await using var db = _factory.Create();
        return await db.TableCatalog
            .Where(t => PostgresFunctions.EqualIgnoringCase(t.ConnectionId, connectionId)
                && PostgresFunctions.EqualIgnoringCase(t.TableName, tableName))
            .DeleteAsync(token: ct)
            .ConfigureAwait(false) > 0;
    }

    /// <inheritdoc/>
    public async Task<int> RemoveConnectionAsync(string connectionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);

        await using var db = _factory.Create();
        return await db.TableCatalog
            .Where(t => PostgresFunctions.EqualIgnoringCase(t.ConnectionId, connectionId))
            .DeleteAsync(token: ct)
            .ConfigureAwait(false);
    }
}
