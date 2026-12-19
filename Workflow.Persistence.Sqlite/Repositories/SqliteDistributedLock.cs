// <copyright file="SqliteDistributedLock.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Repositories;

using System.Globalization;
using Microsoft.Data.Sqlite;
using Workflow.Persistence.Abstractions;

/// <summary>
/// <see cref="IDistributedLock"/> over the <c>distributed_locks</c> table. "Now" is SQLite's own
/// clock (the single host's), evaluated inside each statement.
/// </summary>
public sealed class SqliteDistributedLock : IDistributedLock
{
    // Unix ms from SQLite's clock.
    private const string Now = "CAST((julianday('now') - 2440587.5) * 86400000 AS INTEGER)";

    private readonly string _connectionString;

    /// <summary>Initializes a new instance of the <see cref="SqliteDistributedLock"/> class.</summary>
    /// <param name="connectionString">The SQLite connection string.</param>
    public SqliteDistributedLock(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    /// <inheritdoc/>
    public async Task<ILockLease?> TryAcquireAsync(string name, TimeSpan ttl, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var owner = Guid.NewGuid().ToString("N");

        var token = await ScalarAsync(
            $"""
            INSERT INTO distributed_locks (name, owner_id, fencing_token, expires_at)
            VALUES ($n, $o, 1, {Now} + $ttl)
            ON CONFLICT (name) DO UPDATE SET
                owner_id = excluded.owner_id,
                fencing_token = distributed_locks.fencing_token + 1,
                expires_at = excluded.expires_at
            WHERE distributed_locks.expires_at <= {Now}
            RETURNING fencing_token;
            """,
            name,
            owner,
            null,
            Ms(ttl),
            ct).ConfigureAwait(false);

        if (token is null)
        {
            return null;
        }

        var t = token.Value;
        return new DistributedLockLease(
            name,
            t,
            async (ttl2, c) => await ExecAsync(
                $"UPDATE distributed_locks SET expires_at = {Now} + $ttl WHERE name = $n AND owner_id = $o AND fencing_token = $t AND expires_at > {Now}",
                name,
                owner,
                t,
                Ms(ttl2),
                c).ConfigureAwait(false),
            async c => await ExecAsync(
                $"UPDATE distributed_locks SET expires_at = {Now} WHERE name = $n AND owner_id = $o AND fencing_token = $t AND expires_at > {Now}",
                name,
                owner,
                t,
                0,
                c).ConfigureAwait(false));
    }

    private static long Ms(TimeSpan ttl)
    {
        if (ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "ttl must be positive");
        }

        return (long)Math.Ceiling(ttl.TotalMilliseconds);
    }

    private static void Bind(SqliteCommand cmd, string name, string owner, long? token, long ttlMs)
    {
        cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$o", owner);
        cmd.Parameters.AddWithValue("$ttl", ttlMs);
        if (token is not null)
        {
            cmd.Parameters.AddWithValue("$t", token.Value);
        }
    }

    private async Task<long?> ScalarAsync(string sql, string name, string owner, long? token, long ttlMs, CancellationToken ct)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        // Take the write lock up front and commit explicitly. On its own, a RETURNING statement commits
        // when its reader is disposed, which the driver doesn't retry: contention would throw "locked".
        await using var tx = conn.BeginTransaction(deferred: false);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        Bind(cmd, name, owner, token, ttlMs);
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return result is null or DBNull ? null : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    private async Task<bool> ExecAsync(string sql, string name, string owner, long token, long ttlMs, CancellationToken ct)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        Bind(cmd, name, owner, token, ttlMs);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }
}
