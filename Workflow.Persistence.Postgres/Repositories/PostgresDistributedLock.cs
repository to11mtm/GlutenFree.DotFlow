// <copyright file="PostgresDistributedLock.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Repositories;

using LinqToDB;
using LinqToDB.Async;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Postgres.Data;
using Workflow.Persistence.Postgres.Data.Entities;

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

        // Each statement decides by itself: the first takes over a lease that has expired, the second adds the row of a new name, and at most one
        // caller succeeds with either. Rows are never deleted, so nobody can take a lock between the two that the other would then miss.
        var taken = await db.DistributedLocks
            .Where(l => l.Name == name && l.ExpiresAt <= PostgresFunctions.Clock())
            .Set(l => l.OwnerId, owner)
            .Set(l => l.FencingToken, l => l.FencingToken + 1)
            .Set(l => l.ExpiresAt, () => PostgresFunctions.ClockPlus(length))
            .UpdateWithOutputAsync((_, l) => l.FencingToken)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        long? acquired = taken is [var next] ? next : null;
        if (acquired is null && await db.DistributedLocks
            .InsertOrUpdateAsync(
                () => new DistributedLockEntity { Name = name, OwnerId = owner, FencingToken = 1, ExpiresAt = PostgresFunctions.ClockPlus(length) },
                null,
                ct)
            .ConfigureAwait(false) == 1)
        {
            acquired = 1;
        }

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
