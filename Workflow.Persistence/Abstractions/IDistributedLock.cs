// <copyright file="IDistributedLock.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Abstractions;

/// <summary>
/// Named, leased mutual exclusion between nodes sharing one persistence store (Phase 4.4.5).
/// </summary>
/// <remarks>
/// <para>Contract every implementation honours:</para>
/// <list type="bullet">
///   <item>Expiry is decided by the store's clock (the database's), never by a node's clock.</item>
///   <item>Acquire is one atomic statement: of many concurrent callers for a free name, exactly one wins.</item>
///   <item>The fencing token of a name strictly increases on every successful acquire, including after
///   release or expiry. The record of a name is never deleted, so the counter cannot reset.</item>
///   <item>Renew and release succeed only for the current owner AND token, and renew only while the
///   lease has not expired, so a stale holder cannot extend or free someone else's lease.</item>
/// </list>
/// Downstream writes that matter should carry <see cref="ILockLease.FencingToken"/> and reject a lower one.
/// </remarks>
public interface IDistributedLock
{
    /// <summary>Tries to take the lease on <paramref name="name"/> for <paramref name="ttl"/>; <c>null</c> if it is held.</summary>
    /// <param name="name">The lock name.</param>
    /// <param name="ttl">How long the lease lasts unless renewed; must be positive.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The lease handle, or <c>null</c> when another holder has an unexpired lease.</returns>
    Task<ILockLease?> TryAcquireAsync(string name, TimeSpan ttl, CancellationToken ct = default);
}

/// <summary>A held lease. Disposing releases it.</summary>
public interface ILockLease : IAsyncDisposable
{
    /// <summary>Gets the lock name.</summary>
    string Name { get; }

    /// <summary>Gets the fencing token issued with this lease; larger for every later acquire of the same name.</summary>
    long FencingToken { get; }

    /// <summary>Extends the lease to <paramref name="ttl"/> from now; <c>false</c> if it expired or was taken over.</summary>
    /// <param name="ttl">The new lease length.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether the lease is still ours and was extended.</returns>
    Task<bool> RenewAsync(TimeSpan ttl, CancellationToken ct = default);

    /// <summary>Gives the lease up; <c>false</c> if it was no longer ours. Safe to call more than once.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether this call released a lease we still owned.</returns>
    Task<bool> ReleaseAsync(CancellationToken ct = default);
}
