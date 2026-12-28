// <copyright file="SqliteDistributedLock.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Repositories;

using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Data;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Sqlite.Data;
using Workflow.Persistence.Sqlite.Data.Entities;

/// <summary>
/// <see cref="IDistributedLock"/> over the <c>distributed_locks</c> table. "Now" is SQLite's own
/// clock (the single host's), evaluated inside each statement.
/// </summary>
public sealed class SqliteDistributedLock : IDistributedLock
{
    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="SqliteDistributedLock"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    public SqliteDistributedLock(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <summary>Initializes a new instance of the <see cref="SqliteDistributedLock"/> class.</summary>
    /// <param name="connectionString">The connection string.</param>
    public SqliteDistributedLock(string connectionString)
        : this(new WorkflowDataConnectionFactory(connectionString))
    {
    }

    /// <inheritdoc/>
    public async Task<ILockLease?> TryAcquireAsync(string name, TimeSpan ttl, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var owner = Guid.NewGuid().ToString("N");
        var length = Milliseconds(ttl);

        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);

        // Take the write lock up front and commit explicitly. On its own, a RETURNING statement commits
        // when its reader is disposed, which the driver doesn't retry: contention would throw "locked".
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);

        // Takes over a lease that has expired, or adds the row of a new name.
        var taken = await db.DistributedLocks
            .Where(l => l.Name == name && l.ExpiresAt <= SqliteFunctions.UnixMilliseconds())
            .Set(l => l.OwnerId, owner)
            .Set(l => l.FencingToken, l => l.FencingToken + 1)
            .Set(l => l.ExpiresAt, () => SqliteFunctions.UnixMilliseconds() + length)
            .UpdateWithOutputAsync((_, l) => l.FencingToken)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        long? acquired = taken is [var next] ? next : null;
        if (acquired is null && await db.DistributedLocks
            .InsertOrUpdateAsync(
                () => new DistributedLockEntity { Name = name, OwnerId = owner, FencingToken = 1, ExpiresAt = SqliteFunctions.UnixMilliseconds() + length },
                null,
                ct)
            .ConfigureAwait(false) == 1)
        {
            acquired = 1;
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return acquired is { } token
            ? new DistributedLockLease(name, token, (more, c) => RenewAsync(name, owner, token, more, c), c => ReleaseAsync(name, owner, token, c))
            : null;
    }

    private static long Milliseconds(TimeSpan ttl)
    {
        if (ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "ttl must be positive");
        }

        return (long)Math.Ceiling(ttl.TotalMilliseconds);
    }

    private async Task<bool> RenewAsync(string name, string owner, long token, TimeSpan ttl, CancellationToken ct)
    {
        var length = Milliseconds(ttl);
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        return await db.DistributedLocks
            .Where(l => l.Name == name && l.OwnerId == owner && l.FencingToken == token && l.ExpiresAt > SqliteFunctions.UnixMilliseconds())
            .Set(l => l.ExpiresAt, () => SqliteFunctions.UnixMilliseconds() + length)
            .UpdateAsync(token: ct)
            .ConfigureAwait(false) == 1;
    }

    private async Task<bool> ReleaseAsync(string name, string owner, long token, CancellationToken ct)
    {
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        return await db.DistributedLocks
            .Where(l => l.Name == name && l.OwnerId == owner && l.FencingToken == token && l.ExpiresAt > SqliteFunctions.UnixMilliseconds())
            .Set(l => l.ExpiresAt, () => SqliteFunctions.UnixMilliseconds())
            .UpdateAsync(token: ct)
            .ConfigureAwait(false) == 1;
    }
}
