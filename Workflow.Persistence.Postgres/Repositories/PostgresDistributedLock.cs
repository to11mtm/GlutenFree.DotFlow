// <copyright file="PostgresDistributedLock.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Repositories;

using System.Globalization;
using Npgsql;
using Workflow.Persistence.Abstractions;

/// <summary>
/// <see cref="IDistributedLock"/> over the <c>distributed_locks</c> table. Expiry is compared with
/// Postgres's <c>clock_timestamp()</c> inside each statement, so node clocks never matter.
/// </summary>
public sealed class PostgresDistributedLock : IDistributedLock
{
    private readonly string _connectionString;

    /// <summary>Initializes a new instance of the <see cref="PostgresDistributedLock"/> class.</summary>
    /// <param name="connectionString">The Npgsql connection string.</param>
    public PostgresDistributedLock(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    /// <inheritdoc/>
    public async Task<ILockLease?> TryAcquireAsync(string name, TimeSpan ttl, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var owner = Guid.NewGuid().ToString("N");
        var secs = Secs(ttl);

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO distributed_locks (name, owner_id, fencing_token, expires_at)
            VALUES (@n, @o, 1, clock_timestamp() + @ttl * interval '1 second')
            ON CONFLICT (name) DO UPDATE SET
                owner_id = EXCLUDED.owner_id,
                fencing_token = distributed_locks.fencing_token + 1,
                expires_at = EXCLUDED.expires_at
            WHERE distributed_locks.expires_at <= clock_timestamp()
            RETURNING fencing_token;
            """;
        cmd.Parameters.AddWithValue("n", name);
        cmd.Parameters.AddWithValue("o", owner);
        cmd.Parameters.AddWithValue("ttl", secs);
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (result is null or DBNull)
        {
            return null;
        }

        var token = Convert.ToInt64(result, CultureInfo.InvariantCulture);
        return new DistributedLockLease(
            name,
            token,
            (ttl2, c) => ExecAsync(
                "UPDATE distributed_locks SET expires_at = clock_timestamp() + @ttl * interval '1 second' WHERE name = @n AND owner_id = @o AND fencing_token = @t AND expires_at > clock_timestamp()",
                name,
                owner,
                token,
                Secs(ttl2),
                c),
            c => ExecAsync(
                "UPDATE distributed_locks SET expires_at = clock_timestamp() WHERE name = @n AND owner_id = @o AND fencing_token = @t AND expires_at > clock_timestamp()",
                name,
                owner,
                token,
                null,
                c));
    }

    private static double Secs(TimeSpan ttl)
    {
        if (ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "ttl must be positive");
        }

        return ttl.TotalSeconds;
    }

    private async Task<bool> ExecAsync(string sql, string name, string owner, long token, double? secs, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("n", name);
        cmd.Parameters.AddWithValue("o", owner);
        cmd.Parameters.AddWithValue("t", token);
        if (secs is not null)
        {
            cmd.Parameters.AddWithValue("ttl", secs.Value);
        }

        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }
}
