// <copyright file="SqliteExecutionOwnershipStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Repositories;

using Microsoft.Data.Sqlite;
using Workflow.Persistence.Abstractions;

/// <summary>
/// SQLite <see cref="IExecutionOwnershipStore"/>. Every conditional method is one SQL statement
/// whose affected-row count is the result.
/// </summary>
public sealed class SqliteExecutionOwnershipStore : IExecutionOwnershipStore
{
    private readonly string _connectionString;

    /// <summary>Initializes a new instance of the <see cref="SqliteExecutionOwnershipStore"/> class.</summary>
    /// <param name="connectionString">The SQLite connection string.</param>
    public SqliteExecutionOwnershipStore(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    /// <inheritdoc/>
    public Task<bool> TryCreateAsync(Guid executionId, Guid workflowId, string owner, bool resumable, CancellationToken ct = default)
        => ExecuteAsync(
            "INSERT INTO execution_ownership (execution_id, workflow_id, owner, resumable) " +
            "VALUES (@id, @wf, @owner, @resumable) ON CONFLICT (execution_id) DO NOTHING",
            ct,
            ("@id", executionId.ToString()),
            ("@wf", workflowId.ToString()),
            ("@owner", owner),
            ("@resumable", resumable ? 1 : 0));

    /// <inheritdoc/>
    public Task<bool> TrySaveCheckpointAsync(Guid executionId, string owner, long sequence, byte[] checkpoint, CancellationToken ct = default)
        => ExecuteAsync(
            "UPDATE execution_ownership SET checkpoint = @cp, sequence = @seq, " +
            "updated_at = strftime('%Y-%m-%dT%H:%M:%fZ', 'now') " +
            "WHERE execution_id = @id AND owner = @owner AND sequence < @seq",
            ct,
            ("@id", executionId.ToString()),
            ("@owner", owner),
            ("@seq", sequence),
            ("@cp", checkpoint));

    /// <inheritdoc/>
    public Task<bool> TryClaimAsync(Guid executionId, string expectedOwner, string newOwner, CancellationToken ct = default)
        => ExecuteAsync(
            "UPDATE execution_ownership SET owner = @new, updated_at = strftime('%Y-%m-%dT%H:%M:%fZ', 'now') " +
            "WHERE execution_id = @id AND owner = @expected",
            ct,
            ("@id", executionId.ToString()),
            ("@expected", expectedOwner),
            ("@new", newOwner));

    /// <inheritdoc/>
    public Task<bool> TryRemoveAsync(Guid executionId, string owner, CancellationToken ct = default)
        => ExecuteAsync(
            "DELETE FROM execution_ownership WHERE execution_id = @id AND owner = @owner",
            ct,
            ("@id", executionId.ToString()),
            ("@owner", owner));

    /// <inheritdoc/>
    public async Task<ExecutionOwnership?> GetAsync(Guid executionId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT workflow_id, owner, resumable, sequence, checkpoint FROM execution_ownership WHERE execution_id = @id";
        cmd.Parameters.AddWithValue("@id", executionId.ToString());
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return new ExecutionOwnership(
            executionId,
            Guid.Parse(reader.GetString(0)),
            reader.GetString(1),
            reader.GetInt32(2) != 0,
            reader.GetInt64(3),
            reader.IsDBNull(4) ? null : (byte[])reader[4]);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ExecutionOwnership>> ListAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT execution_id, workflow_id, owner, resumable, sequence FROM execution_ownership " +
            $"WHERE owner <> '{IRunWaitStore.ParkedOwner}'";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<ExecutionOwnership>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new ExecutionOwnership(
                Guid.Parse(reader.GetString(0)),
                Guid.Parse(reader.GetString(1)),
                reader.GetString(2),
                reader.GetInt32(3) != 0,
                reader.GetInt64(4),
                null));
        }

        return rows;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        return conn;
    }

    private async Task<bool> ExecuteAsync(string sql, CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }
}
