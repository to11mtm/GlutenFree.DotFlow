// <copyright file="SqliteWorkflowTableCatalog.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Repositories;

using System.Text.Json;
using LinqToDB;
using LinqToDB.Async;
using Workflow.Modules.Database.Abstractions;
using Workflow.Persistence.Sqlite.Data;
using Workflow.Persistence.Sqlite.Data.Entities;

/// <summary>
/// SQLite <see cref="IWorkflowTableCatalog"/>: table definitions survive a restart and are shared by the
/// processes that use the same file.
/// </summary>
/// <remarks>
/// Nothing is cached. Connection ids and table names are case-insensitive through the <c>NOCASE</c>
/// collation of their columns.
/// </remarks>
public sealed class SqliteWorkflowTableCatalog : IWorkflowTableCatalog
{
    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="SqliteWorkflowTableCatalog"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    public SqliteWorkflowTableCatalog(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<WorkflowTableMetadata>> ListAsync(string connectionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);

        await using var db = _factory.Create();
        var rows = await db.TableCatalog.Where(t => t.ConnectionId == connectionId).ToListAsync(token: ct).ConfigureAwait(false);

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

        var columns = table.Columns is null ? null : JsonSerializer.Serialize(table.Columns);
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        await db.TableCatalog
            .InsertOrUpdateAsync(
                () => new TableCatalogEntity
                {
                    ConnectionId = table.ConnectionId,
                    TableName = table.TableName,
                    SchemaName = table.Schema,
                    Columns = columns,
                    ClrTypeName = table.ClrTypeName,
                    AssemblyName = table.AssemblyName,
                },
                _ => new TableCatalogEntity
                {
                    ConnectionId = table.ConnectionId, // the key too: its casing may have changed
                    TableName = table.TableName,
                    SchemaName = table.Schema,
                    Columns = columns,
                    ClrTypeName = table.ClrTypeName,
                    AssemblyName = table.AssemblyName,
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> RemoveAsync(string connectionId, string tableName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        return await db.TableCatalog
            .Where(t => t.ConnectionId == connectionId && t.TableName == tableName)
            .DeleteAsync(token: ct)
            .ConfigureAwait(false) > 0;
    }

    /// <inheritdoc/>
    public async Task<int> RemoveConnectionAsync(string connectionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);

        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        return await db.TableCatalog
            .Where(t => t.ConnectionId == connectionId)
            .DeleteAsync(token: ct)
            .ConfigureAwait(false);
    }
}
