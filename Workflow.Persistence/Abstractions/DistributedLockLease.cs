// <copyright file="DistributedLockLease.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Abstractions;

/// <summary>Shared <see cref="ILockLease"/> handle: the store-specific renew/release are supplied by the lock.</summary>
public sealed class DistributedLockLease : ILockLease
{
    private readonly Func<TimeSpan, CancellationToken, Task<bool>> _renew;
    private readonly Func<CancellationToken, Task<bool>> _release;
    private int _released;

    /// <summary>Initializes a new instance of the <see cref="DistributedLockLease"/> class.</summary>
    /// <param name="name">The lock name.</param>
    /// <param name="fencingToken">The token issued with this lease.</param>
    /// <param name="renew">Store-side renew (owner and token checked there).</param>
    /// <param name="release">Store-side release (owner and token checked there).</param>
    public DistributedLockLease(
        string name,
        long fencingToken,
        Func<TimeSpan, CancellationToken, Task<bool>> renew,
        Func<CancellationToken, Task<bool>> release)
    {
        Name = name;
        FencingToken = fencingToken;
        _renew = renew;
        _release = release;
    }

    /// <inheritdoc/>
    public string Name { get; }

    /// <inheritdoc/>
    public long FencingToken { get; }

    /// <inheritdoc/>
    public Task<bool> RenewAsync(TimeSpan ttl, CancellationToken ct = default)
    {
        if (ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "ttl must be positive");
        }

        return Volatile.Read(ref _released) == 1 ? Task.FromResult(false) : _renew(ttl, ct);
    }

    /// <inheritdoc/>
    public Task<bool> ReleaseAsync(CancellationToken ct = default)
        => Interlocked.Exchange(ref _released, 1) == 1 ? Task.FromResult(false) : _release(ct);

    /// <inheritdoc/>
    public async ValueTask DisposeAsync() => await ReleaseAsync().ConfigureAwait(false);
}
