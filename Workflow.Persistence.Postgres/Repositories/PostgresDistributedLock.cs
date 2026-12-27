// <copyright file="PostgresDistributedLock.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Repositories;

using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Data;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Postgres.Data;

/// <summary>
/// <see cref="IDistributedLock"/> over the <c>distributed_locks</c> table. Expiry is compared with
/// Postgres's <c>clock_timestamp()</c> inside each statement, so node clocks never matter.
/// </summary>
public sealed class PostgresDistributedLock : IDistributedLock
{
    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="PostgresDistributedLock"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    public PostgresDistributedLock(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <summary>Initializes a new instance of the <see cref="PostgresDistributedLock"/> class.</summary>
    /// <param name="connectionString">The connection string.</param>
    public PostgresDistributedLock(string connectionString)
        : this(new WorkflowDataConnectionFactory(connectionString))
    {
    }

    /// <inheritdoc/>
    public async Task<ILockLease?> TryAcquireAsync(string name, TimeSpan ttl, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var owner = Guid.NewGuid().ToString("N");
        var length = Seconds(ttl);

        await using var db = _factory.Create();

        // SQL, because linq2db has no upsert with a condition, and one statement must decide who gets the lock.
        var acquired = await db.ExecuteAsync<long?>(
            """
            INSERT INTO distributed_locks (name, owner_id, fencing_token, expires_at)
            VALUES (@name, @owner, 1, clock_timestamp() + @length * interval '1 second')
            ON CONFLICT (name) DO UPDATE SET
                owner_id = EXCLUDED.owner_id,
                fencing_token = distributed_locks.fencing_token + 1,
                expires_at = EXCLUDED.expires_at
            WHERE distributed_locks.expires_at <= clock_timestamp()
            RETURNING fencing_token;
            """,
            ct,
            new DataParameter("name", name),
            new DataParameter("owner", owner),
            new DataParameter("length", length)).ConfigureAwait(false);
        return acquired is { } token
            ? new DistributedLockLease(name, token, (more, c) => RenewAsync(name, owner, token, more, c), c => ReleaseAsync(name, owner, token, c))
            : null;
    }

    private static double Seconds(TimeSpan ttl)
    {
        if (ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "ttl must be positive");
        }

        return ttl.TotalSeconds;
    }

    private async Task<bool> RenewAsync(string name, string owner, long token, TimeSpan ttl, CancellationToken ct)
    {
        var length = Seconds(ttl);
        await using var db = _factory.Create();
        return await db.DistributedLocks
            .Where(l => l.Name == name && l.OwnerId == owner && l.FencingToken == token && l.ExpiresAt > PostgresFunctions.Clock())
            .Set(l => l.ExpiresAt, () => PostgresFunctions.ClockPlus(length))
            .UpdateAsync(token: ct)
            .ConfigureAwait(false) == 1;
    }

    private async Task<bool> ReleaseAsync(string name, string owner, long token, CancellationToken ct)
    {
        await using var db = _factory.Create();
        return await db.DistributedLocks
            .Where(l => l.Name == name && l.OwnerId == owner && l.FencingToken == token && l.ExpiresAt > PostgresFunctions.Clock())
            .Set(l => l.ExpiresAt, () => PostgresFunctions.Clock())
            .UpdateAsync(token: ct)
            .ConfigureAwait(false) == 1;
    }
}
