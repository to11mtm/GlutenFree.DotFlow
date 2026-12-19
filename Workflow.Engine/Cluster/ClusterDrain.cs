// <copyright file="ClusterDrain.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

using Akka.Actor;
using Akka.Cluster;
using Microsoft.Extensions.Logging;

/// <summary>How a drain ended.</summary>
public enum DrainOutcome
{
    /// <summary>No unfinished run was left (the node is marked draining).</summary>
    Drained,

    /// <summary>The timeout passed with runs still unfinished; they are released when the node leaves.</summary>
    TimedOut,

    /// <summary>The node was downed or removed, so nothing was waited for: its runs are recovered elsewhere.</summary>
    Skipped,
}

/// <summary>
/// Phase 4.4.6 — the first step of a graceful stop, before CoordinatedShutdown: stop taking new runs and wait for
/// the ones executing here. A node that has been downed or removed skips it, because its runs are already being
/// recovered by the others.
/// </summary>
public static class ClusterDrain
{
    /// <summary>Gets a value indicating whether the node is no longer a working member (downed, leaving or gone).</summary>
    /// <param name="system">The actor system.</param>
    /// <returns><c>true</c> when waiting for runs would be pointless.</returns>
    public static bool IsOutOfTheCluster(ActorSystem system)
    {
        ArgumentNullException.ThrowIfNull(system);
        if (system.WhenTerminated.IsCompleted)
        {
            return true;
        }

        var cluster = Akka.Cluster.Cluster.Get(system);
        return cluster.IsTerminated || cluster.SelfMember.Status is MemberStatus.Down or MemberStatus.Exiting or MemberStatus.Removed;
    }

    /// <summary>Marks the node draining and waits for its unfinished runs, up to <paramref name="timeout"/>.</summary>
    /// <param name="system">The actor system.</param>
    /// <param name="drain">The node's drain state.</param>
    /// <param name="timeout">The longest wait; zero marks the node draining and returns.</param>
    /// <param name="logger">Where to say what happened (optional).</param>
    /// <param name="cancellationToken">Cancels the wait (as a timeout).</param>
    /// <returns>How it ended.</returns>
    public static async Task<DrainOutcome> RunAsync(
        ActorSystem system,
        NodeDrain drain,
        TimeSpan timeout,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(drain);

        if (IsOutOfTheCluster(system))
        {
            logger?.LogInformation("This node is no longer a cluster member; skipping the drain (its runs are recovered by the others)");
            return DrainOutcome.Skipped;
        }

        var idle = drain.BeginDrain();
        logger?.LogInformation("Draining: this node starts no new runs; waiting up to {Timeout} for {Active} unfinished run(s)", timeout, drain.Active);
        if (idle.IsCompleted)
        {
            return DrainOutcome.Drained;
        }

        if (timeout <= TimeSpan.Zero)
        {
            return DrainOutcome.TimedOut;
        }

        // Removed while waiting (downed by the resolver): the rest of this node's runs are recovered elsewhere.
        var removed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Akka.Cluster.Cluster.Get(system).RegisterOnMemberRemoved(() => removed.TrySetResult());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timer = Task.Delay(timeout, stop.Token);
        var first = await Task.WhenAny(idle, removed.Task, timer).ConfigureAwait(false);
        stop.Cancel();

        if (first == idle)
        {
            logger?.LogInformation("Drained: no unfinished run is left on this node");
            return DrainOutcome.Drained;
        }

        if (first == removed.Task)
        {
            logger?.LogWarning("This node was removed from the cluster while draining; its runs are recovered by the others");
            return DrainOutcome.Skipped;
        }

        logger?.LogWarning("Drain timed out with {Active} unfinished run(s); they are released and recovered by other nodes", drain.Active);
        return DrainOutcome.TimedOut;
    }
}
