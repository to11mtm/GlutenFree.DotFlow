// <copyright file="ExecutorLifecycleOptions.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Models;

using System;

/// <summary>
/// How long a finished <see cref="Workflow.Engine.Actors.WorkflowExecutor"/> stays alive (§12.2).
/// Register an instance in DI to override the defaults; when none is registered the defaults apply.
/// </summary>
/// <remarks>
/// After a run reaches Completed/Failed/Cancelled, the executor stops once its persistence writes
/// are acknowledged AND <see cref="TerminalGracePeriod"/> has passed. During the grace period
/// status queries still get the rich live answer (node states, progress); afterwards they fall back
/// to execution history. Paused runs are never stopped.
/// </remarks>
public sealed record ExecutorLifecycleOptions
{
    /// <summary>Gets the defaults used when no options are registered.</summary>
    public static ExecutorLifecycleOptions Default { get; } = new();

    /// <summary>
    /// Gets how long a finished executor keeps answering live status before it stops.
    /// <see cref="TimeSpan.Zero"/> stops it as soon as persistence drains.
    /// </summary>
    public TimeSpan TerminalGracePeriod { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Gets how long after the grace period to wait for outstanding persistence acks before
    /// stopping anyway (a hung write must not keep the actor alive forever).
    /// </summary>
    /// <remarks>
    /// Without clustering it doesn't apply to the end of the run: the executor stays until that is saved, because
    /// nobody else would save it. In a cluster the execution entity finishes the job.
    /// </remarks>
    public TimeSpan PersistenceAckTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets the first wait before the begin or the end of a run is written again after a failure; it doubles up to
    /// <see cref="RecordRetryMaxDelay"/>.
    /// </summary>
    public TimeSpan RecordRetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets the longest wait between those attempts.</summary>
    public TimeSpan RecordRetryMaxDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets how long to keep trying to write the begin of a run. After that it fails, without having run a node.</summary>
    public TimeSpan BeginTimeLimit { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Gets how often an execution that is still running looks for the answers its nodes wait for. It is told about them
    /// at once; this finds one whose message got lost.
    /// </summary>
    public TimeSpan WaitPollInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets how near a deadline may be for a waiting execution to stay in memory. Putting it aside for a moment isn't
    /// worth it, and a parked one is woken a few seconds late.
    /// </summary>
    public TimeSpan ParkAhead { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets the wait after attempt number <paramref name="attempt"/> (0-based) failed.</summary>
    /// <param name="attempt">The attempt that just failed.</param>
    /// <returns>The delay.</returns>
    internal TimeSpan RecordBackoff(int attempt)
        => TimeSpan.FromTicks((long)Math.Min(RecordRetryDelay.Ticks * Math.Pow(2, Math.Min(attempt, 20)), RecordRetryMaxDelay.Ticks));
}
