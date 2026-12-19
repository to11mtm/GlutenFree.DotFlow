// <copyright file="SqliteWorkflowTableCatalog.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Repositories;

using System.Text.Json;
using Microsoft.Data.Sqlite;
using Workflow.Modules.Database.Abstractions;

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
    private const string Columns = "connection_id, table_name, schema_name, columns, clr_type_name, assembly_name";

    private readonly string _connectionString;

    /// <summary>Initializes a new instance of the <see cref="SqliteWorkflowTableCatalog"/> class.</summary>
    /// <param name="connectionString">The SQLite connection string of the persistence database.</param>
    public SqliteWorkflowTableCatalog(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<WorkflowTableMetadata>> ListAsync(string connectionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new SqliteCommand($"SELECT {Columns} FROM table_catalog WHERE connection_id = @connection", conn);
        cmd.Parameters.Add(Text("connection", connectionId));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);

        var tables = new List<WorkflowTableMetadata>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var columns = NullableText(reader, 3);
            tables.Add(new WorkflowTableMetadata(
                ConnectionId: reader.GetString(0),
                TableName: reader.GetString(1),
                Schema: NullableText(reader, 2),
                Columns: columns is null ? null : JsonSerializer.Deserialize<List<WorkflowColumnMetadata>>(columns),
                ClrTypeName: NullableText(reader, 4),
                AssemblyName: NullableText(reader, 5)));
        }

        // Sorted here, so that the order doesn't depend on the database's collation.
        return tables.OrderBy(t => t.TableName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <inheritdoc/>
    public Task UpsertAsync(WorkflowTableMetadata table, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(table.ConnectionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(table.TableName);

        return ExecuteAsync(
            $"INSERT INTO table_catalog ({Columns}) VALUES (@connection, @table, @schema, @columns, @clr, @assembly) " +
            "ON CONFLICT (connection_id, table_name) DO UPDATE SET " +
            "connection_id = excluded.connection_id, table_name = excluded.table_name, " +
            "schema_name = excluded.schema_name, columns = excluded.columns, " +
            "clr_type_name = excluded.clr_type_name, assembly_name = excluded.assembly_name",
            ct,
            Text("connection", table.ConnectionId),
            Text("table", table.TableName),
            Text("schema", table.Schema),
            Text("columns", table.Columns is null ? null : JsonSerializer.Serialize(table.Columns)),
            Text("clr", table.ClrTypeName),
            Text("assembly", table.AssemblyName));
    }

    /// <inheritdoc/>
    public async Task<bool> RemoveAsync(string connectionId, string tableName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        return await ExecuteAsync(
            "DELETE FROM table_catalog WHERE connection_id = @connection AND table_name = @table",
            ct,
            Text("connection", connectionId),
            Text("table", tableName)).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc/>
    public Task<int> RemoveConnectionAsync(string connectionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        return ExecuteAsync("DELETE FROM table_catalog WHERE connection_id = @connection", ct, Text("connection", connectionId));
    }

    private static SqliteParameter Text(string name, string? value)
        => new("@" + name, (object?)value ?? DBNull.Value);

    private static string? NullableText(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private async Task<int> ExecuteAsync(string sql, CancellationToken ct, params SqliteParameter[] parameters)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new SqliteCommand(sql, conn);
        cmd.Parameters.AddRange(parameters);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
