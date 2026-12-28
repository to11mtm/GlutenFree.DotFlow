// <copyright file="ActorWorkflowExecutionService.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Execution;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using LanguageExt;
using Microsoft.Extensions.Logging;
using Workflow.Api.Observability;
using Workflow.Api.Webhooks;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>
/// 🚀 Default <see cref="IWorkflowExecutionService"/> — dispatches through the Akka
/// <c>WorkflowSupervisor</c> and falls back to persisted history for terminal executions (2.7.2)~ ✨.
/// </summary>
public sealed class ActorWorkflowExecutionService : IWorkflowExecutionService
{
    private static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(15);

    /// <summary>How long a status request waits for the record of a run that has just ended.</summary>
    private static readonly TimeSpan RecordWait = TimeSpan.FromSeconds(1);

    /// <summary>The same for a caller that waits for the run anyway.</summary>
    private static readonly TimeSpan RecordWaitSync = TimeSpan.FromSeconds(5);

    private readonly WorkflowSupervisorActorRef supervisor;
    private readonly IWorkflowRepository workflows;
    private readonly IExecutionHistoryRepository history;
    private readonly IAuditLog? audit;
    private readonly IRunWaitStore? waits;
    private readonly RunStarter starter;
    private readonly ILogger<ActorWorkflowExecutionService> logger;

    /// <summary>Initializes a new instance of the <see cref="ActorWorkflowExecutionService"/> class~ 🚀.</summary>
    /// <param name="supervisor">The supervisor actor ref.</param>
    /// <param name="workflows">The workflow repository.</param>
    /// <param name="history">The execution history repository.</param>
    /// <param name="metrics">The execution metrics seam.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="cluster">The cluster options; with clustering enabled the executing node counts the run, not this one.</param>
    /// <param name="audit">The audit log, if the store keeps one.</param>
    /// <param name="stores">The stores, for what a waiting run waits for.</param>
    public ActorWorkflowExecutionService(
        WorkflowSupervisorActorRef supervisor,
        IWorkflowRepository workflows,
        IExecutionHistoryRepository history,
        IWorkflowMetrics metrics,
        ILogger<ActorWorkflowExecutionService> logger,
        Workflow.Engine.Cluster.ClusterOptions? cluster = null,
        IAuditLog? audit = null,
        IPersistenceProvider? stores = null)
    {
        this.supervisor = supervisor;
        this.workflows = workflows;
        this.history = history;
        this.starter = new RunStarter(supervisor, history, metrics, cluster is { Enabled: true }, logger);
        this.logger = logger;
        this.audit = audit;
        this.waits = stores?.RunWaits;
    }

    /// <inheritdoc/>
    public async Task<StartResult> StartAsync(
        Guid definitionId,
        IReadOnlyDictionary<string, object?> inputs,
        ExecutionStartOptions options,
        int? revision = null,
        StartReference? reference = null,
        CancellationToken ct = default)
    {
        // First: an earlier request got an answer, whatever became of the workflow since.
        if (reference is not null && await this.FindRepeatedAsync(inputs, options, revision, reference, ct).ConfigureAwait(false) is { } repeated)
        {
            return repeated;
        }

        var definition = await this.workflows.GetByIdAsync(definitionId, ct).ConfigureAwait(false);
        if (definition is null)
        {
            return new StartResult(false, Guid.Empty, new[] { $"Workflow '{definitionId}' was not found." });
        }

        if (revision is { } number)
        {
            if (!this.workflows.SupportsRevisions)
            {
                return new StartResult(false, Guid.Empty, new[] { "This server's store keeps no workflow revisions, so it can't run a particular one." });
            }

            // Checked here for a clear answer; the supervisor loads it again and starts nothing if it can't.
            if (await this.workflows.GetRevisionAsync(definitionId, number, ct).ConfigureAwait(false) is not { } requested)
            {
                return new StartResult(false, Guid.Empty, new[] { $"Workflow '{definitionId}' has no revision {number}." }) { RevisionMissing = true };
            }

            definition = requested;
        }

        return await this.starter
                .StartAsync(definition, inputs, options, revision, reference?.ToRecord(inputs, options, revision), ct)
                .ConfigureAwait(false)
            ?? await this.FindRepeatedAsync(inputs, options, revision, reference!, ct).ConfigureAwait(false) // an equal request was faster
            ?? throw new InvalidOperationException("The run of this idempotency key is gone.");
    }

    /// <inheritdoc/>
    public async Task<StartResult?> FindRepeatedAsync(
        IReadOnlyDictionary<string, object?> inputs,
        ExecutionStartOptions options,
        int? revision,
        StartReference reference,
        CancellationToken ct = default)
    {
        if (reference.IdempotencyKey is not { } key)
        {
            return null;
        }

        if (!this.history.SupportsRequestKeys)
        {
            // Ignoring the key would break the promise that comes with it.
            return new StartResult(false, Guid.Empty, new[] { "This server's store can't keep idempotency keys, so it takes no request with one. It needs SQLite or Postgres for the run history." });
        }

        var run = await this.history.FindByRequestKeyAsync(StartReference.CallerOf(options), key, ct).ConfigureAwait(false);
        if (run is null)
        {
            return null;
        }

        if (!reference.IsSameAs(run.Request!.Key!, inputs, options, revision))
        {
            return new StartResult(false, Guid.Empty, new[] { "This idempotency key was already used for a different request." }) { KeyReused = true };
        }

        var known = new StartResult(true, run.ExecutionId, Array.Empty<string>()) { Replayed = true };
        if (run.State != ExecutionState.Pending
            || await this.workflows.GetByIdAsync(run.WorkflowId, ct).ConfigureAwait(false) is not { } definition)
        {
            return known;
        }

        // Accepted, but maybe nobody started it: the server that accepted it may be gone. Ask for it again, as the
        // revision it was accepted with.
        var accepted = this.workflows.SupportsRevisions ? run.WorkflowRevision ?? revision : revision;
        return await this.starter.PlaceAsync(run.ExecutionId, definition, inputs, options, accepted, repeatable: true, ct).ConfigureAwait(false) with { Replayed = true };
    }

    /// <inheritdoc/>
    public async Task<ExecutionStatusResult?> GetStatusAsync(Guid executionId, CancellationToken ct = default)
    {
        var (status, live) = await this.FindAsync(executionId, ct).ConfigureAwait(false);
        return live && status is not null && IsTerminal(status.State)
            ? await this.WithRecordAsync(status, RecordWait, ct).ConfigureAwait(false)
            : status;
    }

    // The executor of a finished run still answers for a while, but only the record has the outputs. It is written a
    // moment after the run ends; if it isn't there in time, the live status is what there is.
    private async Task<ExecutionStatusResult> WithRecordAsync(ExecutionStatusResult live, TimeSpan wait, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                var record = await this.history.GetExecutionAsync(live.ExecutionId, ct).ConfigureAwait(false);
                if (record is not null && IsTerminal(record.State))
                {
                    return live with { State = record.State, EndTime = record.CompletedAt, Error = record.Error, Outputs = record.Outputs };
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                this.logger.LogDebug(ex, "Could not read the record of {ExecutionId}", live.ExecutionId);
            }

            if (clock.Elapsed >= wait)
            {
                return live;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false);
        }
    }

    // Null: no executor has the run, or none answered in time.
    private async Task<ExecutionStatusResult?> AskExecutorAsync(Guid executionId, CancellationToken ct)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(AskTimeout);
        try
        {
            var status = await this.supervisor.ActorRef
                .Ask<WorkflowStatusResponse>(new GetWorkflowStatus(executionId), Timeout.InfiniteTimeSpan, cancellationToken: linkedCts.Token)
                .ConfigureAwait(false);

            return FromLiveStatus(status);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Unknown/terminal execution (supervisor replied Status.Failure): history knows~
            this.logger.LogDebug("📊 Live status unavailable for {ExecutionId}, trying history~", executionId);
            return null;
        }
    }

    // Live: an executor answered. Otherwise the status is what history says.
    private async Task<(ExecutionStatusResult? Status, bool Live)> FindAsync(Guid executionId, CancellationToken ct)
    {
        // 1️⃣ Try the live actor status~
        if (await this.AskExecutorAsync(executionId, ct).ConfigureAwait(false) is { } live)
        {
            return (live, true);
        }

        // 2️⃣ Fall back to persisted history: the whole record, because a finished run's status has its outputs~
        var record = await this.history.GetExecutionAsync(executionId, ct).ConfigureAwait(false);
        if (record is null)
        {
            return (null, false);
        }

        // §12.2: finished executors stop, so history is the normal source for done runs — include
        // per-node states (latest record per node; loop bodies record one per iteration)~
        var nodes = await this.history.GetNodeStatesAsync(executionId, ct).ConfigureAwait(false);
        var recorded = FromHistory(record, nodes);
        if (record.State != ExecutionState.Waiting || this.waits is null)
        {
            return (recorded, false);
        }

        // A waiting node has no record before its wait is over.
        var states = new Dictionary<string, string>(recorded.NodeStates, StringComparer.Ordinal);
        foreach (var wait in await this.waits.ListOpenAsync(executionId, ct).ConfigureAwait(false))
        {
            states[wait.NodeId] = nameof(NodeExecutionState.Waiting);
        }

        return (recorded with { NodeStates = states }, false);
    }

    /// <inheritdoc/>
    public async Task<bool> CancelAsync(Guid executionId, ChangeContext change, CancellationToken ct = default)
    {
        // Only its state matters here, not its values or nodes.
        var live = await this.AskExecutorAsync(executionId, ct).ConfigureAwait(false);
        var run = live is null ? await this.history.GetExecutionSummaryAsync(executionId, ct).ConfigureAwait(false) : null;
        if ((live?.State ?? run?.State) is not { } state)
        {
            return false;
        }

        if (IsTerminal(state))
        {
            return true; // already over: nothing to cancel, nothing to record
        }

        // First, so that no run is cancelled without a trace: if this fails, the run goes on.
        if (this.audit is not null)
        {
            run ??= await this.history.GetExecutionSummaryAsync(executionId, ct).ConfigureAwait(false);
            await this.audit.RecordAsync(
                new AuditEntry(
                    change,
                    AuditActions.RunCancel,
                    AuditTargets.Run,
                    executionId,
                    run?.WorkflowRevision,
                    run is null ? null : new Dictionary<string, string> { ["workflowId"] = run.WorkflowId.ToString() }),
                ct).ConfigureAwait(false);
        }

        var cancel = new CancelExecution(executionId, change.Actor);

        // Accepted but not begun, or stored while it waits, and no executor to tell: end the record, and whoever would
        // still begin or continue it doesn't.
        var now = DateTimeOffset.UtcNow;
        if (live is null && state is ExecutionState.Pending or ExecutionState.Waiting
            && await this.history
                .EndExecutionAsync(executionId, ExecutionState.Cancelled, now, cancel.Description, onlyFrom: state, ct: ct)
                .ConfigureAwait(false) == EndExecutionResult.Ended)
        {
            if (state == ExecutionState.Waiting)
            {
                this.supervisor.ActorRef.Tell(new ParkedRunCancelled(executionId, cancel.Description, now));
            }

            return true;
        }

        // Fire-and-forget cancel through the supervisor (the executor doesn't reply to Ask)~ 🛑
        this.supervisor.ActorRef.Tell(cancel);
        return true;
    }

    /// <inheritdoc/>
    public async Task<(StartResult Start, ExecutionStatusResult? Final, bool TimedOut)> StartAndWaitAsync(
        Guid definitionId,
        IReadOnlyDictionary<string, object?> inputs,
        ExecutionStartOptions options,
        TimeSpan timeout,
        int? revision = null,
        StartReference? reference = null,
        CancellationToken ct = default)
    {
        var start = await this.StartAsync(definitionId, inputs, options, revision, reference, ct).ConfigureAwait(false);
        if (!start.Success)
        {
            return (start, null, false);
        }

        var deadline = DateTimeOffset.UtcNow + timeout;
        var delay = TimeSpan.FromMilliseconds(50);

        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var (status, live) = await this.FindAsync(start.ExecutionId, ct).ConfigureAwait(false);
            if (status is not null && IsTerminal(status.State))
            {
                return (start, live ? await this.WithRecordAsync(status, RecordWaitSync, ct).ConfigureAwait(false) : status, false);
            }

            await Task.Delay(delay, ct).ConfigureAwait(false);
            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 500));
        }

        var last = await this.GetStatusAsync(start.ExecutionId, ct).ConfigureAwait(false);
        if (last is not null && IsTerminal(last.State))
        {
            return (start, last, false);
        }

        return (start, last, true);
    }

    private static bool IsTerminal(ExecutionState state)
        => state is ExecutionState.Completed or ExecutionState.Failed or ExecutionState.Cancelled;

    private static ExecutionStatusResult FromLiveStatus(WorkflowStatusResponse s)
    {
        var nodeStates = new Dictionary<string, string>();
        foreach (var kv in s.NodeStates)
        {
            nodeStates[kv.Key] = kv.Value.ToString();
        }

        return new ExecutionStatusResult(
            s.ExecutionId,
            s.State,
            s.Progress,
            nodeStates,
            s.StartTime,
            s.EndTime.IsSome ? s.EndTime.IfNone(default(DateTimeOffset)) : null,
            s.Error.IsSome ? s.Error.IfNone(string.Empty) : null,
            null);
    }

    private static ExecutionStatusResult FromHistory(
        Workflow.Persistence.Models.ExecutionRecord r,
        IReadOnlyList<Workflow.Persistence.Models.NodeState> nodes)
        => new(
            r.ExecutionId,
            r.State,
            r.State is ExecutionState.Completed ? 100 : 0,
            nodes
                .GroupBy(n => n.NodeId, StringComparer.Ordinal)
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderBy(n => n.StartedAt).ThenBy(n => n.CompletedAt).Last().State.ToString(),
                    StringComparer.Ordinal),
            r.StartedAt,
            r.CompletedAt,
            r.Error,
            r.Outputs);
}
