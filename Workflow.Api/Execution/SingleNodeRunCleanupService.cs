// <copyright file="SingleNodeRunCleanupService.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Execution;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Workflow.Api.Webhooks;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>
/// Without clustering, runs die with their process. This ends the records they leave behind: runs that an earlier
/// process was running, and runs that were accepted but never started. In a cluster, recovery does both. Runs that wait
/// (<see cref="ExecutionState.Waiting"/>) are left alone: they belong to no process, and the supervisor continues them.
/// </summary>
/// <remarks>
/// It acts only while it holds the lock <see cref="LockName"/>, so that a second process on the same database (not
/// supported without clustering, but it happens, for instance during a restart) doesn't fail the first one's runs.
/// The lock excludes other processes only if the store has one: SQLite and Postgres do, NATS doesn't.
/// </remarks>
public sealed class SingleNodeRunCleanupService : BackgroundService
{
    /// <summary>The lock that says which process runs the workflows of this database.</summary>
    public const string LockName = "single-node-host";

    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(10);

    private readonly Func<IExecutionHistoryRepository> history;
    private readonly IDistributedLock locks;
    private readonly WorkflowSupervisorActorRef supervisor;
    private readonly ILogger<SingleNodeRunCleanupService> logger;
    private readonly LocalWaitServices? waits;
    private readonly TimeSpan pendingLimit;
    private readonly TimeSpan lease;
    private readonly TimeSpan pause;

    /// <summary>Initializes a new instance of the <see cref="SingleNodeRunCleanupService"/> class.</summary>
    /// <param name="history">Gets the execution history; a store that can't give one mustn't keep the server from starting.</param>
    /// <param name="locks">The locks of the same database.</param>
    /// <param name="supervisor">The supervisor, which knows the runs of this process.</param>
    /// <param name="options">The settings.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="waits">Where runs with a wait have their ownership rows, if this server keeps waits.</param>
    public SingleNodeRunCleanupService(
        Func<IExecutionHistoryRepository> history,
        IDistributedLock locks,
        WorkflowSupervisorActorRef supervisor,
        RunCleanupOptions options,
        ILogger<SingleNodeRunCleanupService> logger,
        LocalWaitServices? waits = null)
    {
        options.ThrowIfInvalid();
        this.history = history;
        this.locks = locks;
        this.supervisor = supervisor;
        this.logger = logger;
        this.waits = waits;
        this.pendingLimit = TimeSpan.FromSeconds(options.PendingLimitSeconds);
        this.lease = TimeSpan.FromSeconds(options.HostLeaseSeconds);
        this.pause = this.lease / 3;
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                var held = await this.AcquireAsync(stoppingToken).ConfigureAwait(false);
                try
                {
                    await this.CleanWhileHeldAsync(held, stoppingToken).ConfigureAwait(false);
                }
                finally
                {
                    await this.ReleaseAsync(held).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping. The lease was released, so the next process needn't wait for it.
        }
    }

    private async Task<ILockLease> AcquireAsync(CancellationToken ct)
    {
        var since = DateTimeOffset.UtcNow;
        var warned = false;
        while (true)
        {
            try
            {
                if (await this.locks.TryAcquireAsync(LockName, this.lease, ct).ConfigureAwait(false) is { } held)
                {
                    return held;
                }

                // A lease that outlives its own length is being renewed: that is a live process, not a crashed one.
                if (!warned && DateTimeOffset.UtcNow - since > this.lease + this.pause)
                {
                    warned = true;
                    this.logger.LogWarning(
                        "Another DotFlow process uses this database. Without clustering that isn't supported: runs that a stopped process leaves unfinished are not cleaned up while the other process is there");
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                this.logger.LogWarning(ex, "Could not take the lock {Lock}; trying again", LockName);
            }

            await Task.Delay(this.pause, ct).ConfigureAwait(false);
        }
    }

    // Returns when the lease is lost.
    private async Task CleanWhileHeldAsync(ILockLease held, CancellationToken ct)
    {
        // Runs from before this moment are this process's own or nobody's.
        var heldSince = DateTimeOffset.UtcNow;
        var leftBehindDone = false;
        while (true)
        {
            try
            {
                leftBehindDone = leftBehindDone
                    || (await this.FailLeftBehindAsync(held, heldSince, ct).ConfigureAwait(false) && await this.RemoveLeftRowsAsync(ct).ConfigureAwait(false));
                foreach (var id in await LeftBehindRuns.FailNeverStartedAsync(this.history(), this.pendingLimit, ct).ConfigureAwait(false))
                {
                    this.logger.LogWarning("Run {ExecutionId} was accepted but never started; failed it", id);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                this.logger.LogWarning(ex, "Could not clean up unfinished runs; trying again");
            }

            await Task.Delay(this.pause, ct).ConfigureAwait(false);
            if (!await this.RenewAsync(held, ct).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    /// <summary>Fails the runs of processes that are gone. One that was just taken after its wait waits again instead: nothing of it had begun.</summary>
    /// <returns>Whether all of them were handled.</returns>
    private async Task<bool> FailLeftBehindAsync(ILockLease held, DateTimeOffset startedBefore, CancellationToken ct)
    {
        while (true)
        {
            var runs = await this.history()
                .GetExecutionsInStateAsync(ExecutionState.Running, startedBefore, LeftBehindRuns.BatchSize, ct)
                .ConfigureAwait(false);
            var ended = 0;
            var justTaken = runs.Count == 0 || this.waits is null
                ? new Dictionary<Guid, string>()
                : (await this.waits.Ownership.ListAsync(ct).ConfigureAwait(false)).Where(row => row.JustTaken && row.Owner != this.waits.Owner).ToDictionary(row => row.ExecutionId, row => row.Owner);
            foreach (var run in runs)
            {
                switch (await this.IsRunningHereAsync(run.ExecutionId, ct).ConfigureAwait(false))
                {
                    case true:
                        continue;
                    case null:
                        return false; // the engine doesn't answer: don't wait for every run while the lease runs out
                }

                if (justTaken.TryGetValue(run.ExecutionId, out var gone) && await this.waits!.Waits.TryReturnAsync(run.ExecutionId, gone, ct).ConfigureAwait(false))
                {
                    ended++;
                    this.logger.LogInformation("Run {ExecutionId} was just going on after its wait when an earlier process stopped; it goes on now", run.ExecutionId);
                    continue;
                }

                // It may have ended by itself between the two questions; then its own end stays.
                if (await this.history()
                    .EndExecutionAsync(run.ExecutionId, ExecutionState.Failed, DateTimeOffset.UtcNow, LeftBehindRuns.ProcessStopped, onlyFrom: ExecutionState.Running, ct: ct)
                    .ConfigureAwait(false) == EndExecutionResult.Ended)
                {
                    ended++;
                    this.logger.LogWarning("Run {ExecutionId} was unfinished when an earlier process stopped; failed it", run.ExecutionId);
                }
            }

            // A full batch: there may be more. One without progress holds only runs to leave alone.
            if (runs.Count < LeftBehindRuns.BatchSize)
            {
                return true;
            }

            if (ended == 0 || !await this.RenewAsync(held, ct).ConfigureAwait(false))
            {
                return false;
            }
        }
    }

    // After the runs themselves: a row of another owner whose run has an end, or none in history, is of no use.
    private async Task<bool> RemoveLeftRowsAsync(CancellationToken ct)
    {
        if (this.waits is not { } local)
        {
            return true;
        }

        // The rows first: whoever adds one has recorded the run before.
        var rows = (await local.Ownership.ListAsync(ct).ConfigureAwait(false)).Where(row => row.Owner != local.Owner).ToList();
        var runs = await this.history().GetExecutionSummariesAsync(rows.Select(row => row.ExecutionId).ToList(), ct).ConfigureAwait(false);
        foreach (var row in rows)
        {
            if (runs.GetValueOrDefault(row.ExecutionId) is null or { State: ExecutionState.Completed or ExecutionState.Failed or ExecutionState.Cancelled })
            {
                await local.Ownership.TryRemoveAsync(row.ExecutionId, row.Owner, ct).ConfigureAwait(false);
            }
        }

        return true;
    }

    private async Task ReleaseAsync(ILockLease held)
    {
        try
        {
            await held.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger.LogInformation(ex, "Could not release the lock {Lock}; it expires by itself", LockName);
        }
    }

    // Null: no answer, so don't touch the run.
    private async Task<bool?> IsRunningHereAsync(Guid executionId, CancellationToken ct)
    {
        try
        {
            await this.supervisor.ActorRef.Ask<WorkflowStatusResponse>(new GetWorkflowStatus(executionId), StatusTimeout, ct).ConfigureAwait(false);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false; // the supervisor's "not found"
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<bool> RenewAsync(ILockLease held, CancellationToken ct)
    {
        try
        {
            if (await held.RenewAsync(this.lease, ct).ConfigureAwait(false))
            {
                return true;
            }

            this.logger.LogWarning("Lost the lock {Lock} (the database was away for too long); taking it again", LockName);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            this.logger.LogWarning(ex, "Could not renew the lock {Lock}; taking it again", LockName);
        }

        return false;
    }
}
