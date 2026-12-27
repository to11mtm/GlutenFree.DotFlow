// <copyright file="WorkflowSupervisor.Waits.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Actors;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Event;
using LanguageExt;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Engine.Models;
using Workflow.Persistence.Abstractions;

/// <summary>
/// Runs that wait, on a server without a cluster (docs/architecture/plans/14-durable-wait.md, W5). What the execution
/// entity and the recovery coordinator do in a cluster, this actor does for its own runs: it lets go of a parked run, looks
/// for waits that are over, and takes the run again.
/// </summary>
/// <remarks>
/// While a run is changing hands (its executor is leaving, or it is being taken) nobody can say anything about it. What
/// comes for it then is kept, and looked at again afterwards. That includes the question whether it is running: the
/// clean-up of an earlier process's runs would otherwise fail a run that is just being taken.
/// </remarks>
public partial class WorkflowSupervisor
{
    private readonly LocalWaitServices? localWaits;

    // The waits of the active runs; they say whether the run has an ownership row.
    private readonly Dictionary<Guid, LocalRunWaits> waitsOfRuns = new();

    // The runs that change hands, and what came for them meanwhile.
    private readonly Dictionary<Guid, List<(object Message, IActorRef Sender)>> undecided = new();

    private readonly CancellationTokenSource waitsStopping = new();
    private ICancelable? dueTimer;
    private bool findingDue;

    private void StartLookingForDueRuns()
    {
        if (this.localWaits is { } local)
        {
            this.dueTimer = Context.System.Scheduler.ScheduleTellRepeatedlyCancelable(
                TimeSpan.Zero, local.Options.WakeScanInterval, Self, FindDue.Instance, Self);
        }
    }

    private void StopLookingForDueRuns()
    {
        this.dueTimer?.Cancel();
        this.waitsStopping.Cancel();
    }

    private LocalRunWaits? WaitsOf(Guid executionId, Guid workflowId, bool parkedBefore)
        => this.localWaits is { } local
            ? this.waitsOfRuns[executionId] = new LocalRunWaits(local, executionId, workflowId, parkedBefore)
            : null;

    // True when the message has to wait until it is clear who has the run.
    private bool HoldWhileUndecided(Guid executionId, object message)
    {
        if (!this.undecided.TryGetValue(executionId, out var held))
        {
            return false;
        }

        held.Add((message, Sender));
        return true;
    }

    private void Decided(Guid executionId)
    {
        if (this.undecided.Remove(executionId, out var held))
        {
            foreach (var (message, sender) in held)
            {
                Self.Tell(message, sender);
            }
        }
    }

    private void HandleWaitAnswered(WaitAnswered message)
    {
        if (this.executionRegion is not null)
        {
            this.executionRegion.Region.Forward(message);
        }
        else if (this.HoldWhileUndecided(message.ExecutionId, message))
        {
            // later
        }
        else if (this.activeWorkflows.TryGetValue(message.ExecutionId, out var executor))
        {
            executor.Forward(message);
        }
        else
        {
            this.Take(message.ExecutionId);
        }
    }

    private void HandleWakeExecution(WakeExecution message)
    {
        if (this.executionRegion is not null)
        {
            this.executionRegion.Region.Forward(message);
        }
        else if (!this.activeWorkflows.ContainsKey(message.ExecutionId) && !this.undecided.ContainsKey(message.ExecutionId))
        {
            this.Take(message.ExecutionId);
        }
    }

    // ── Letting go ────────────────────────────────────────────────────────────────────────────

    private void HandleExecutionParked(ExecutionParked message)
    {
        this.undecided.TryAdd(message.ExecutionId, new());
        Sender.Tell(StopParked.Instance);
    }

    private void AfterExecutorStopped(Guid executionId)
    {
        this.waitsOfRuns.Remove(executionId, out var waits);
        if (this.undecided.ContainsKey(executionId))
        {
            // Parked: its row says so and stays.
            Context.System.EventStream.Publish(new ExecutionLeftNode(executionId));
            this.Decided(executionId);
            return;
        }

        if (waits is { HasRow: true })
        {
            // The end is in history by now, or nobody will write it; the executor doesn't stop before.
            _ = this.RemoveRowAsync(executionId);
        }
    }

    // A row that stays is removed at the next start.
    private async Task RemoveRowAsync(Guid executionId)
    {
        var local = this.localWaits!;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await local.Ownership.TryRemoveAsync(executionId, local.Owner).ConfigureAwait(false);
                return;
            }
            catch (Exception)
            {
                try
                {
                    await Task.Delay(local.Options.Backoff(attempt), this.waitsStopping.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    // ── Taking a run ──────────────────────────────────────────────────────────────────────────

    private void StartFindingDue()
    {
        if (this.findingDue)
        {
            return;
        }

        this.findingDue = true;
        var local = this.localWaits!;
        Task.Run(async () =>
        {
            try
            {
                return new DueFound(await local.Waits.FindDueAsync(DateTimeOffset.UtcNow, Math.Max(1, local.Options.MaxRecoveriesPerScan)).ConfigureAwait(false), null);
            }
            catch (Exception ex)
            {
                return new DueFound(Array.Empty<Guid>(), ex);
            }
        }).PipeTo(Self);
    }

    private void HandleDueFound(DueFound found)
    {
        this.findingDue = false;
        if (found.Error is not null)
        {
            this.log.Warning("Could not look for runs whose wait is over: {0}", found.Error.Message);
        }

        foreach (var id in found.Runs)
        {
            this.HandleWakeExecution(new WakeExecution(id));
        }
    }

    private void Take(Guid executionId)
    {
        if (this.localWaits is not { } local)
        {
            return;
        }

        this.undecided[executionId] = new();
        var stopping = this.waitsStopping.Token;
        Task.Run(async () =>
        {
            var taken = await ParkedRuns.TakeAsync(local.Waits, local.Ownership, local.History, executionId, local.Owner, local.Options, stopping).ConfigureAwait(false);
            if (!taken.Ok)
            {
                return new ParkedRunTaken(executionId, null, null, taken.Error);
            }

            switch (RecoveryPlanner.DecideWake(executionId, taken.Row, taken.History, local.Protector, local.Codec))
            {
                case RecoveryPlan.Resume resume:
                    return new ParkedRunTaken(executionId, resume.Checkpoint, null, null);

                case RecoveryPlan.Fail fail:
                    await FailAsync(local, executionId, fail.Reason, stopping).ConfigureAwait(false);
                    return new ParkedRunTaken(executionId, null, fail.Reason, null);

                default:
                    return new ParkedRunTaken(executionId, null, null, null); // it ended meanwhile
            }
        }).PipeTo(Self);
    }

    private static async Task FailAsync(LocalWaitServices local, Guid executionId, string reason, CancellationToken stopping)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await local.History.EndExecutionAsync(executionId, ExecutionState.Failed, DateTimeOffset.UtcNow, reason).ConfigureAwait(false);
                await local.Ownership.TryRemoveAsync(executionId, local.Owner).ConfigureAwait(false);
                return;
            }
            catch (Exception)
            {
                try
                {
                    await Task.Delay(local.Options.Backoff(attempt), stopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return; // it is Running in history, and the next start fails it
                }
            }
        }
    }

    private void HandleParkedRunTaken(ParkedRunTaken taken)
    {
        var id = taken.ExecutionId;
        if (taken.Error is not null)
        {
            this.log.Warning("Could not continue execution {0} after its wait; it is tried again: {1}", id, taken.Error.Message);
        }

        if (taken.Failure is { } reason)
        {
            this.PublishFailure(id, reason);
        }

        if (taken.Checkpoint is { } checkpoint)
        {
            try
            {
                this.log.Info("Execution {0} goes on after its wait, from checkpoint {1}", id, checkpoint.Sequence);
                this.CreateExecutor(id, checkpoint.Definition, new Dictionary<string, object?>(checkpoint.Inputs), checkpoint.StartOptions, checkpoint)
                    .Tell(new StartExecution(id));
            }
            catch (Exception ex)
            {
                this.log.Error(ex, "Could not continue execution {0} after its wait", id);
                this.waitsOfRuns.Remove(id);
                reason = $"The execution could not go on after its wait ({ex.GetType().Name}).";
                _ = FailAsync(this.localWaits!, id, reason, this.waitsStopping.Token);
                this.PublishFailure(id, reason);
            }
        }

        this.Decided(id);
    }

    private void PublishFailure(Guid executionId, string reason)
    {
        this.log.Error("Execution {0} failed: {1}", executionId, reason);
        var stream = Context.System.EventStream;
        stream.Publish(new ExecutionStateChanged(executionId, ExecutionState.Waiting, ExecutionState.Failed, DateTimeOffset.UtcNow));
        stream.Publish(new WorkflowFailed(executionId, new InvalidOperationException(reason), TimeSpan.Zero, Option<HashMap<string, object?>>.None));
    }

    // ── Cancelling a parked run ───────────────────────────────────────────────────────────────

    // False when this server keeps no waits, so it can't be parked.
    private bool CancelIfParked(CancelExecution cancel)
    {
        if (this.localWaits is not { } local)
        {
            return false;
        }

        var requester = Sender;
        var stopping = this.waitsStopping.Token;
        Task.Run(async () => new ParkedCancelTried(
            await ParkedRuns.CancelAsync(local.History, cancel.ExecutionId, cancel.Description, local.Options, stopping).ConfigureAwait(false),
            cancel.ExecutionId,
            requester)).PipeTo(Self);
        return true;
    }

    private void HandleParkedCancelTried(ParkedCancelTried tried)
    {
        if (tried.Cancelled is { } cancelled)
        {
            cancelled.Publish(Context.System.EventStream);
            return;
        }

        this.log.Warning("⚠️ Cancellation requested for unknown execution {ExecutionId}", tried.ExecutionId);
        tried.Requester.Tell(new Status.Failure(new InvalidOperationException($"Execution {tried.ExecutionId} not found")));
    }

    // Checkpoint: go on from it. Failure: it was failed for this reason. Neither: it isn't ours.
    private sealed record ParkedRunTaken(Guid ExecutionId, ExecutionCheckpoint? Checkpoint, string? Failure, Exception? Error);

    private sealed record ParkedCancelTried(ParkedRunCancelled? Cancelled, Guid ExecutionId, IActorRef Requester);

    private sealed record DueFound(IReadOnlyList<Guid> Runs, Exception? Error);

    private sealed class FindDue
    {
        public static readonly FindDue Instance = new();
    }
}
