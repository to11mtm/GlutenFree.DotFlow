// <copyright file="PostgresExecutionOwnershipStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Repositories;

using Npgsql;
using NpgsqlTypes;
using Workflow.Persistence.Abstractions;

/// <summary>
/// Postgres <see cref="IExecutionOwnershipStore"/>. Every conditional method is one SQL statement
/// whose affected-row count is the result; <c>updated_at</c> comes from the database clock.
/// </summary>
public sealed class PostgresExecutionOwnershipStore : IExecutionOwnershipStore
{
    private readonly string _connectionString;

    /// <summary>Initializes a new instance of the <see cref="PostgresExecutionOwnershipStore"/> class.</summary>
    /// <param name="connectionString">The Npgsql connection string.</param>
    public PostgresExecutionOwnershipStore(string connectionString)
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
            new NpgsqlParameter("id", executionId),
            new NpgsqlParameter("wf", workflowId),
            new NpgsqlParameter("owner", owner),
            new NpgsqlParameter("resumable", resumable));

    /// <inheritdoc/>
    public Task<bool> TrySaveCheckpointAsync(Guid executionId, string owner, long sequence, byte[] checkpoint, CancellationToken ct = default)
        => ExecuteAsync(
            "UPDATE execution_ownership SET checkpoint = @cp, sequence = @seq, updated_at = now() " +
            "WHERE execution_id = @id AND owner = @owner AND sequence < @seq",
            ct,
            new NpgsqlParameter("id", executionId),
            new NpgsqlParameter("owner", owner),
            new NpgsqlParameter("seq", sequence),
            new NpgsqlParameter("cp", NpgsqlDbType.Bytea) { Value = checkpoint });

    /// <inheritdoc/>
    public Task<bool> TryClaimAsync(Guid executionId, string expectedOwner, string newOwner, CancellationToken ct = default)
        => ExecuteAsync(
            "UPDATE execution_ownership SET owner = @new, updated_at = now() " +
            "WHERE execution_id = @id AND owner = @expected",
            ct,
            new NpgsqlParameter("id", executionId),
            new NpgsqlParameter("expected", expectedOwner),
            new NpgsqlParameter("new", newOwner));

    /// <inheritdoc/>
    public Task<bool> TryRemoveAsync(Guid executionId, string owner, CancellationToken ct = default)
        => ExecuteAsync(
            "DELETE FROM execution_ownership WHERE execution_id = @id AND owner = @owner",
            ct,
            new NpgsqlParameter("id", executionId),
            new NpgsqlParameter("owner", owner));

    /// <inheritdoc/>
    public async Task<ExecutionOwnership?> GetAsync(Guid executionId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "SELECT workflow_id, owner, resumable, sequence, checkpoint FROM execution_ownership WHERE execution_id = @id", conn);
        cmd.Parameters.AddWithValue("id", executionId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return new ExecutionOwnership(
            executionId,
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetBoolean(2),
            reader.GetInt64(3),
            reader.IsDBNull(4) ? null : reader.GetFieldValue<byte[]>(4));
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ExecutionOwnership>> ListAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "SELECT execution_id, workflow_id, owner, resumable, sequence FROM execution_ownership " +
            $"WHERE owner <> '{IRunWaitStore.ParkedOwner}'", conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<ExecutionOwnership>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new ExecutionOwnership(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.GetBoolean(3),
                reader.GetInt64(4),
                null));
        }

        return rows;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        return conn;
    }

    private async Task<bool> ExecuteAsync(string sql, CancellationToken ct, params NpgsqlParameter[] args)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddRange(args);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }
}
