// <copyright file="ExecutionPlacementServices.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

using Akka.Actor;
using Microsoft.Extensions.Logging;
using Workflow.Core.Models;
using Workflow.Engine.Actors;
using Workflow.Engine.Messages;
using Workflow.Engine.Models;
using Workflow.Engine.Services;
using Workflow.Persistence.Abstractions;

/// <summary>What an executor is started with.</summary>
/// <param name="ExecutionId">The execution id.</param>
/// <param name="Definition">The definition to run.</param>
/// <param name="Inputs">The workflow inputs.</param>
/// <param name="ServiceProvider">The host's services.</param>
/// <param name="StartOptions">The start options.</param>
/// <param name="CheckpointSink">Where a resumable run saves checkpoints; <c>null</c> for others.</param>
/// <param name="ResumeFrom">The checkpoint to continue from; <c>null</c> for a new run.</param>
/// <param name="StillOwned">Asks the store whether this node still owns the run; the executor asks before it writes.</param>
/// <param name="Waits">The execution's waits; <c>null</c> when this server can't keep them.</param>
public sealed record ExecutorStart(
    Guid ExecutionId,
    WorkflowDefinition Definition,
    Dictionary<string, object?> Inputs,
    IServiceProvider ServiceProvider,
    ExecutionStartOptions? StartOptions,
    IExecutionCheckpointSink? CheckpointSink,
    ExecutionCheckpoint? ResumeFrom,
    Func<Task<bool>>? StillOwned = null,
    IRunWaits? Waits = null);

/// <summary>Builds the <see cref="Props"/> of the <c>WorkflowExecutor</c> for a start. The one place that calls <c>WorkflowExecutor.Props</c>.</summary>
/// <param name="start">What to start it with.</param>
/// <returns>The props.</returns>
public delegate Props ExecutorPropsFactory(ExecutorStart start);

/// <summary>The default <see cref="ExecutorPropsFactory"/>: the one call to <c>WorkflowExecutor.Props</c>.</summary>
public static class ExecutorPropsFactories
{
    /// <summary>Builds executor props for a start.</summary>
    /// <param name="start">What to start it with.</param>
    /// <returns>The props.</returns>
    public static Props Default(ExecutorStart start)
    {
        ArgumentNullException.ThrowIfNull(start);
        return WorkflowExecutor.Props(
            start.ExecutionId,
            start.Definition,
            start.Inputs,
            start.ServiceProvider,
            start.StartOptions,
            start.CheckpointSink,
            start.ResumeFrom,
            start.StillOwned,
            start.Waits);
    }
}

/// <summary>Timings of placement and recovery.</summary>
public sealed class ExecutionPlacementOptions
{
    /// <summary>
    /// Gets or sets how long an owner must have been gone before its runs are recovered, so a
    /// partitioned minority has stopped (its split-brain resolver downs it within the same
    /// stable-after). Defaults to the resolver's stable-after plus a margin.
    /// </summary>
    public TimeSpan DownRemovalMargin { get; set; } = TimeSpan.FromSeconds(25);

    /// <summary>Gets or sets the slow timer that rescans the ownership rows.</summary>
    public TimeSpan ScanInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Gets or sets how long a run may stay accepted but not begun before it is failed as never started.</summary>
    public TimeSpan PendingLimit { get; set; } = LeftBehindRuns.DefaultPendingLimit;

    /// <summary>Gets or sets how often to look for such runs.</summary>
    public TimeSpan PendingScanInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Gets or sets how often to look for parked runs whose wait is over.</summary>
    public TimeSpan WakeScanInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets or sets the most recoveries started per scan; the rest wait for the next one.</summary>
    public int MaxRecoveriesPerScan { get; set; } = 200;

    /// <summary>
    /// Gets or sets the first wait when a store call is retried (finishing the history of an ended run and removing
    /// its row, confirming ownership); it doubles up to <see cref="RetryMaxDelay"/>.
    /// </summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets or sets the longest wait between retries.</summary>
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets the wait before retry number <paramref name="attempt"/> (0-based): growing, capped.</summary>
    /// <param name="attempt">The attempt that just failed.</param>
    /// <returns>The delay.</returns>
    public TimeSpan Backoff(int attempt)
    {
        var factor = Math.Pow(2, Math.Min(attempt, 20));
        var ticks = Math.Min(this.RetryDelay.Ticks * factor, this.RetryMaxDelay.Ticks);
        return TimeSpan.FromTicks((long)ticks);
    }
}

/// <summary>Everything the execution entity and the recovery coordinator need.</summary>
public sealed class ExecutionPlacementServices
{
    /// <summary>Gets the ownership store.</summary>
    public required IExecutionOwnershipStore Ownership { get; init; }

    /// <summary>Gets the execution history (needed to fail or finish recovered runs).</summary>
    public required IExecutionHistoryRepository History { get; init; }

    /// <summary>Gets the store of waits; <c>null</c> when there is none, and then a node can't wait.</summary>
    public IRunWaitStore? RunWaits { get; init; }

    /// <summary>Gets the host's services, handed to executors.</summary>
    public required IServiceProvider ServiceProvider { get; init; }

    /// <summary>Gets the executor props factory.</summary>
    public required ExecutorPropsFactory ExecutorProps { get; init; }

    /// <summary>Gets the checkpoint encryption.</summary>
    public required IExecutionCheckpointProtector Protector { get; init; }

    /// <summary>Gets the checkpoint serializer.</summary>
    public required ExecutionCheckpointCodec Codec { get; init; }

    /// <summary>Gets or sets this node's drain state (shared by its entities and the host's shutdown).</summary>
    public NodeDrain Drain { get; set; } = new();

    /// <summary>Gets or sets the logger factory (null = no logging from the sink).</summary>
    public ILoggerFactory? LoggerFactory { get; set; }

    /// <summary>Gets or sets the timings.</summary>
    public ExecutionPlacementOptions Options { get; set; } = new();

    /// <summary>Creates the sink of a resumable run owned by <paramref name="owner"/>.</summary>
    /// <param name="owner">The owner string.</param>
    /// <returns>The sink.</returns>
    public IExecutionCheckpointSink CreateSink(string owner)
        => new ExecutionCheckpointSink(
            this.Ownership,
            owner,
            this.Protector,
            this.Codec,
            (this.LoggerFactory ?? Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance).CreateLogger("Workflow.Cluster.Checkpoint"));
}
