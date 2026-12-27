// <copyright file="SqlServerDistributedLock.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Repositories;

using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Data;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.SqlServer.Data;
using Workflow.Persistence.SqlServer.Data.Entities;

/// <summary>
/// <see cref="IDistributedLock"/> over the <c>distributed_locks</c> table. Expiry is compared with
/// SQL Server's clock inside each statement, so the servers' own clocks never matter. That clock is read when a statement begins: one that
/// had to wait may see a lease that has just ended as still held, but never the other way round.
/// </summary>
public sealed class SqlServerDistributedLock : IDistributedLock
{
    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="SqlServerDistributedLock"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    public SqlServerDistributedLock(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <summary>Initializes a new instance of the <see cref="SqlServerDistributedLock"/> class.</summary>
    /// <param name="connectionString">The connection string.</param>
    public SqlServerDistributedLock(string connectionString)
        : this(new WorkflowDataConnectionFactory(connectionString))
    {
    }

    /// <inheritdoc/>
    public async Task<ILockLease?> TryAcquireAsync(string name, TimeSpan ttl, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var owner = Guid.NewGuid().ToString("N");
        var (seconds, milliseconds) = Length(ttl);

        return await _factory.RunAsync(
            async db =>
            {
                // One statement decides who gets the lock: it adds the row, or takes over one that has expired.
                var acquired = await db.DistributedLocks
                    .Merge(MergeHint.OneAtATime)
                    .Using(db.SelectQuery(() => new { Name = name }))
                    .On(l => l.Name, wanted => wanted.Name)
                    .InsertWhenNotMatched(wanted => new DistributedLockEntity
                    {
                        Name = wanted.Name,
                        OwnerId = owner,
                        FencingToken = 1,
                        ExpiresAt = SqlServerFunctions.ClockPlus(seconds, milliseconds),
                    })
                    .UpdateWhenMatchedAnd(
                        (l, _) => l.ExpiresAt <= SqlServerFunctions.Clock(),
                        (l, _) => new DistributedLockEntity
                        {
                            OwnerId = owner,
                            FencingToken = l.FencingToken + 1,
                            ExpiresAt = SqlServerFunctions.ClockPlus(seconds, milliseconds),
                        })
                    .MergeWithOutputAsync((_, _, l) => l.FencingToken)
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                return acquired is [var token]
                    ? new DistributedLockLease(name, token, (more, c) => RenewAsync(name, owner, token, more, c), c => ReleaseAsync(name, owner, token, c))
                    : null;
            },
            ct).ConfigureAwait(false);
    }

    private static (int Seconds, int Milliseconds) Length(TimeSpan ttl)
    {
        if (ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "ttl must be positive");
        }

        return (checked((int)Math.Floor(ttl.TotalSeconds)), ttl.Milliseconds);
    }

    private async Task<bool> RenewAsync(string name, string owner, long token, TimeSpan ttl, CancellationToken ct)
    {
        var (seconds, milliseconds) = Length(ttl);
        return await _factory.RunAsync(
            async db =>
            {
                return await db.DistributedLocks
                    .Where(l => l.Name == name && l.OwnerId == owner && l.FencingToken == token && l.ExpiresAt > SqlServerFunctions.Clock())
                    .Set(l => l.ExpiresAt, () => SqlServerFunctions.ClockPlus(seconds, milliseconds))
                    .UpdateAsync(token: ct)
                    .ConfigureAwait(false) == 1;
            },
            ct).ConfigureAwait(false);
    }

    private async Task<bool> ReleaseAsync(string name, string owner, long token, CancellationToken ct)
    {
        return await _factory.RunAsync(
            async db =>
            {
                return await db.DistributedLocks
                    .Where(l => l.Name == name && l.OwnerId == owner && l.FencingToken == token && l.ExpiresAt > SqlServerFunctions.Clock())
                    .Set(l => l.ExpiresAt, () => SqlServerFunctions.Clock())
                    .UpdateAsync(token: ct)
                    .ConfigureAwait(false) == 1;
            },
            ct).ConfigureAwait(false);
    }
}
