// <copyright file="SqliteRunWaitStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Repositories;

using System.Globalization;
using Microsoft.Data.Sqlite;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;

/// <summary>SQLite <see cref="IRunWaitStore"/>.</summary>
/// <remarks>Every method locks the run's <c>executions</c> row first and only then touches others, as ending a run does, so they can't block each other for good.</remarks>
public sealed class SqliteRunWaitStore : IRunWaitStore
{
    private const string Running = nameof(ExecutionState.Running);
    private const string Waiting = nameof(ExecutionState.Waiting);

    private readonly string _connectionString;

    /// <summary>Initializes a new instance of the <see cref="SqliteRunWaitStore"/> class.</summary>
    /// <param name="connectionString">The connection string.</param>
    public SqliteRunWaitStore(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    /// <inheritdoc/>
    public async Task<ParkResult> TryParkAsync(ParkedRun run, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.Waits.Count == 0)
        {
            throw new ArgumentException("A run without a wait would never be woken.", nameof(run));
        }

        await using var work = await BeginAsync(ct).ConfigureAwait(false);
        var state = await work.LockRunAsync(run.ExecutionId, ct).ConfigureAwait(false);
        if (state == Waiting)
        {
            // Parked by this very call before, whose answer got lost?
            return await work.ExecuteAsync(
                "UPDATE execution_ownership SET sequence = sequence WHERE execution_id = @id AND owner = @parked AND sequence = @seq",
                ct, ("@id", run.ExecutionId), ("@parked", IRunWaitStore.ParkedOwner), ("@seq", run.Sequence)).ConfigureAwait(false) == 1
                ? ParkResult.Parked
                : ParkResult.NotOwned;
        }

        if (state != Running)
        {
            return ParkResult.NotOwned;
        }

        if (await work.ExecuteAsync(
            "UPDATE execution_ownership SET owner = @parked, checkpoint = @cp, sequence = @seq, updated_at = strftime('%Y-%m-%dT%H:%M:%fZ', 'now') " +
            "WHERE execution_id = @id AND owner = @owner AND sequence < @seq",
            ct,
            ("@id", run.ExecutionId), ("@owner", run.Owner), ("@parked", IRunWaitStore.ParkedOwner), ("@seq", run.Sequence), ("@cp", run.Checkpoint)).ConfigureAwait(false) == 0)
        {
            return ParkResult.NotOwned;
        }

        // The waits of an earlier stop are over, and must not wake the run again.
        await work.ExecuteAsync("UPDATE run_waits SET open = 0 WHERE execution_id = @id", ct, ("@id", run.ExecutionId)).ConfigureAwait(false);
        foreach (var (node, deadline) in run.Waits)
        {
            var opened = await work.ExecuteAsync(
                "INSERT INTO run_waits (execution_id, node_id, open, since, deadline) VALUES (@id, @node, 1, @since, @deadline) " +
                "ON CONFLICT (execution_id, node_id) DO UPDATE SET open = 1, since = COALESCE(run_waits.since, excluded.since), deadline = excluded.deadline " +
                "WHERE run_waits.answered_at IS NULL AND run_waits.timed_out_at IS NULL",
                ct, ("@id", run.ExecutionId), ("@node", node), ("@since", run.At), ("@deadline", deadline)).ConfigureAwait(false);
            if (opened == 0)
            {
                return ParkResult.WaitOver; // without a commit, nothing of the above happened
            }
        }

        await work.SetStateAsync(run.ExecutionId, Waiting, ct).ConfigureAwait(false);
        await work.CommitAsync(ct).ConfigureAwait(false);
        return ParkResult.Parked;
    }

    /// <inheritdoc/>
    public async Task<SignalResult> SignalAsync(Guid executionId, string nodeId, byte[] payload, DateTimeOffset at, CancellationToken ct = default)
    {
        await using var work = await BeginAsync(ct).ConfigureAwait(false);
        var state = await work.LockRunAsync(executionId, ct).ConfigureAwait(false);
        if (state is null or nameof(ExecutionState.Completed) or nameof(ExecutionState.Failed) or nameof(ExecutionState.Cancelled))
        {
            return SignalResult.RunOver;
        }

        if (await work.ExecuteAsync(
            "INSERT INTO run_waits (execution_id, node_id, open, answered_at, payload) VALUES (@id, @node, 0, @at, @payload) " +
            "ON CONFLICT (execution_id, node_id) DO UPDATE SET answered_at = excluded.answered_at, payload = excluded.payload " +
            "WHERE run_waits.answered_at IS NULL AND run_waits.timed_out_at IS NULL",
            ct, ("@id", executionId), ("@node", nodeId), ("@at", at), ("@payload", payload)).ConfigureAwait(false) == 0)
        {
            return (await work.ReadAsync(executionId, nodeId, ct).ConfigureAwait(false)).State == WaitState.TimedOut
                ? SignalResult.TimedOut
                : SignalResult.AlreadyAnswered;
        }

        await work.CommitAsync(ct).ConfigureAwait(false);
        return state == Waiting ? SignalResult.StoredForParked : SignalResult.Stored;
    }

    /// <inheritdoc/>
    public async Task<WaitOutcome?> SettleAsync(Guid executionId, string owner, string nodeId, bool timeOut, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var work = await BeginAsync(ct).ConfigureAwait(false);
        await work.LockRunAsync(executionId, ct).ConfigureAwait(false);
        if (await work.ExecuteAsync(
            "UPDATE execution_ownership SET owner = owner WHERE execution_id = @id AND owner = @owner",
            ct, ("@id", executionId), ("@owner", owner)).ConfigureAwait(false) == 0)
        {
            return null;
        }

        if (timeOut)
        {
            await work.ExecuteAsync(
                "INSERT INTO run_waits (execution_id, node_id, open, timed_out_at) VALUES (@id, @node, 0, @now) " +
                "ON CONFLICT (execution_id, node_id) DO UPDATE SET timed_out_at = excluded.timed_out_at " +
                "WHERE run_waits.answered_at IS NULL AND run_waits.timed_out_at IS NULL",
                ct, ("@id", executionId), ("@node", nodeId), ("@now", now)).ConfigureAwait(false);
        }

        var outcome = await work.ReadAsync(executionId, nodeId, ct).ConfigureAwait(false);
        await work.CommitAsync(ct).ConfigureAwait(false);
        return outcome;
    }

    /// <inheritdoc/>
    public async Task<bool> TryWakeAsync(Guid executionId, string owner, CancellationToken ct = default)
    {
        await using var work = await BeginAsync(ct).ConfigureAwait(false);
        if (await work.LockRunAsync(executionId, ct).ConfigureAwait(false) != Waiting
            || await work.ExecuteAsync(
                "UPDATE execution_ownership SET owner = @owner, updated_at = strftime('%Y-%m-%dT%H:%M:%fZ', 'now') WHERE execution_id = @id AND owner = @parked",
                ct, ("@id", executionId), ("@owner", owner), ("@parked", IRunWaitStore.ParkedOwner)).ConfigureAwait(false) == 0)
        {
            return false;
        }

        await work.SetStateAsync(executionId, Running, ct).ConfigureAwait(false);
        await work.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc/>
    public async Task<bool> TryReturnAsync(Guid executionId, string owner, CancellationToken ct = default)
    {
        await using var work = await BeginAsync(ct).ConfigureAwait(false);
        if (await work.LockRunAsync(executionId, ct).ConfigureAwait(false) != Running
            || await work.ExecuteAsync(
                "UPDATE execution_ownership SET owner = @parked, updated_at = strftime('%Y-%m-%dT%H:%M:%fZ', 'now') WHERE execution_id = @id AND owner = @owner AND checkpoint IS NOT NULL",
                ct, ("@id", executionId), ("@owner", owner), ("@parked", IRunWaitStore.ParkedOwner)).ConfigureAwait(false) == 0)
        {
            return false;
        }

        await work.SetStateAsync(executionId, Waiting, ct).ConfigureAwait(false);
        await work.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<Guid>> FindDueAsync(DateTimeOffset now, int limit, CancellationToken ct = default)
    {
        await using var work = await BeginAsync(ct, write: false).ConfigureAwait(false);
        await using var cmd = work.Command(
            "SELECT w.execution_id FROM run_waits w JOIN execution_ownership o ON o.execution_id = w.execution_id " +
            "WHERE o.owner = @parked AND w.open = 1 AND (w.answered_at IS NOT NULL OR w.deadline <= @now) " +
            "GROUP BY w.execution_id ORDER BY MIN(COALESCE(w.answered_at, w.deadline)) LIMIT @limit",
            ("@parked", IRunWaitStore.ParkedOwner), ("@now", now), ("@limit", limit));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var due = new List<Guid>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            due.Add(Guid.Parse(reader.GetString(0)));
        }

        return due;
    }

    private async Task<Work> BeginAsync(CancellationToken ct, bool write = true)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        // Not deferred: it takes the write lock now, so what is read below stays true until the commit.
        return new Work(conn, conn.BeginTransaction(deferred: !write));
    }

    // One transaction. Disposing it without a commit undoes everything.
    private sealed class Work(SqliteConnection conn, SqliteTransaction tx) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await tx.DisposeAsync().ConfigureAwait(false);
            await conn.DisposeAsync().ConfigureAwait(false);
        }

        public Task CommitAsync(CancellationToken ct) => tx.CommitAsync(ct);

        public SqliteCommand Command(string sql, params (string Name, object? Value)[] args)
        {
            var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            foreach (var (name, value) in args)
            {
                cmd.Parameters.AddWithValue(name, value switch
                {
                    null => DBNull.Value,
                    Guid id => id.ToString(),
                    DateTimeOffset time => time.ToUniversalTime().ToString("O"),
                    _ => value,
                });
            }

            return cmd;
        }

        public async Task<int> ExecuteAsync(string sql, CancellationToken ct, params (string Name, object? Value)[] args)
        {
            await using var cmd = Command(sql, args);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // The state of the run; null when there is none.
        public async Task<string?> LockRunAsync(Guid executionId, CancellationToken ct)
        {
            await using var cmd = Command("SELECT state FROM executions WHERE id = @id", ("@id", executionId));
            return (string?)await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }

        public Task<int> SetStateAsync(Guid executionId, string state, CancellationToken ct)
            => ExecuteAsync("UPDATE executions SET state = @state WHERE id = @id", ct, ("@id", executionId), ("@state", state));

        public async Task<WaitOutcome> ReadAsync(Guid executionId, string nodeId, CancellationToken ct)
        {
            await using var cmd = Command(
                "SELECT answered_at, payload, timed_out_at, since FROM run_waits WHERE execution_id = @id AND node_id = @node",
                ("@id", executionId), ("@node", nodeId));
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return new WaitOutcome(WaitState.Open);
            }

            DateTimeOffset? since = reader.IsDBNull(3) ? null : DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            if (!reader.IsDBNull(0))
            {
                return new WaitOutcome(WaitState.Answered, DateTimeOffset.Parse(reader.GetString(0), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind), (byte[])reader[1], since);
            }

            return reader.IsDBNull(2) ? new WaitOutcome(WaitState.Open, Since: since) : new WaitOutcome(WaitState.TimedOut, DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind), Since: since);
        }
    }
}
