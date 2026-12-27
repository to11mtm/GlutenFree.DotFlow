// <copyright file="ActorWorkflowExecutionService.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Execution;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using LanguageExt;
using Microsoft.Extensions.Logging;
using Workflow.Api.Observability;
using Workflow.Api.Webhooks;
using Workflow.Core.Models;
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

    private readonly WorkflowSupervisorActorRef supervisor;
    private readonly IWorkflowRepository workflows;
    private readonly IExecutionHistoryRepository history;
    private readonly IAuditLog? audit;
    private readonly IWorkflowMetrics metrics;
    private readonly bool clustered;
    private readonly ILogger<ActorWorkflowExecutionService> logger;

    /// <summary>Initializes a new instance of the <see cref="ActorWorkflowExecutionService"/> class~ 🚀.</summary>
    /// <param name="supervisor">The supervisor actor ref.</param>
    /// <param name="workflows">The workflow repository.</param>
    /// <param name="history">The execution history repository.</param>
    /// <param name="metrics">The execution metrics seam.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="cluster">The cluster options; with clustering enabled the executing node counts the run, not this one.</param>
    /// <param name="audit">The audit log, if the store keeps one.</param>
    public ActorWorkflowExecutionService(
        WorkflowSupervisorActorRef supervisor,
        IWorkflowRepository workflows,
        IExecutionHistoryRepository history,
        IWorkflowMetrics metrics,
        ILogger<ActorWorkflowExecutionService> logger,
        Workflow.Engine.Cluster.ClusterOptions? cluster = null,
        IAuditLog? audit = null)
    {
        this.supervisor = supervisor;
        this.workflows = workflows;
        this.history = history;
        this.metrics = metrics;
        this.clustered = cluster is { Enabled: true };
        this.logger = logger;
        this.audit = audit;
    }

    /// <inheritdoc/>
    public async Task<StartResult> StartAsync(
        Guid definitionId,
        IReadOnlyDictionary<string, object?> inputs,
        ExecutionStartOptions options,
        int? revision = null,
        CancellationToken ct = default)
    {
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

        var inputMap = inputs.Aggregate(
            HashMap<string, object?>.Empty,
            (acc, kv) => acc.Add(kv.Key, kv.Value));

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(AskTimeout);

        try
        {
            var response = await this.supervisor.ActorRef
                .Ask<IWorkflowMessage>(
                    new CreateWorkflowInstance(definition.Id, definition, inputMap, options, revision),
                    Timeout.InfiniteTimeSpan, // the linked token is the timeout (Akka 1.6 defaults to 5s)~
                    cancellationToken: linkedCts.Token)
                .ConfigureAwait(false);

            return response switch
            {
                WorkflowInstanceCreated created => this.OnStarted(created.ExecutionId),
                WorkflowInstanceCreationFailed failed => new StartResult(false, Guid.Empty, failed.Errors.ToArray()),
                _ => new StartResult(false, Guid.Empty, new[] { $"Unexpected supervisor response: {response.GetType().Name}" }),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            this.logger.LogError(ex, "🚀 Failed to start workflow {WorkflowId}", definitionId);
            return new StartResult(false, Guid.Empty, new[] { $"Failed to start execution: {ex.Message}" });
        }
    }

    /// <inheritdoc/>
    public async Task<ExecutionStatusResult?> GetStatusAsync(Guid executionId, CancellationToken ct = default)
    {
        // 1️⃣ Try the live actor status~
        using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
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
                // Unknown/terminal execution (supervisor replied Status.Failure) — fall through to history~
                this.logger.LogDebug("📊 Live status unavailable for {ExecutionId}, trying history~", executionId);
            }
        }

        // 2️⃣ Fall back to persisted history~
        var record = await this.history.GetExecutionAsync(executionId, ct).ConfigureAwait(false);
        if (record is null)
        {
            return null;
        }

        // §12.2: finished executors stop, so history is the normal source for done runs — include
        // per-node states (latest record per node; loop bodies record one per iteration)~
        var nodes = await this.history.GetNodeExecutionsAsync(executionId, ct).ConfigureAwait(false);
        return FromHistory(record, nodes);
    }

    /// <inheritdoc/>
    public async Task<bool> CancelAsync(Guid executionId, ChangeContext change, CancellationToken ct = default)
    {
        var status = await this.GetStatusAsync(executionId, ct).ConfigureAwait(false);
        if (status is null)
        {
            return false;
        }

        if (status.State is ExecutionState.Completed or ExecutionState.Failed or ExecutionState.Cancelled)
        {
            return true; // already over: nothing to cancel, nothing to record
        }

        // First, so that no run is cancelled without a trace: if this fails, the run goes on.
        if (this.audit is not null)
        {
            var run = await this.history.GetExecutionAsync(executionId, ct).ConfigureAwait(false);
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

        // Fire-and-forget cancel through the supervisor (the executor doesn't reply to Ask)~ 🛑
        this.supervisor.ActorRef.Tell(new CancelExecution(executionId, change.Actor));
        return true;
    }

    /// <inheritdoc/>
    public async Task<(StartResult Start, ExecutionStatusResult? Final, bool TimedOut)> StartAndWaitAsync(
        Guid definitionId,
        IReadOnlyDictionary<string, object?> inputs,
        ExecutionStartOptions options,
        TimeSpan timeout,
        int? revision = null,
        CancellationToken ct = default)
    {
        var start = await this.StartAsync(definitionId, inputs, options, revision, ct).ConfigureAwait(false);
        if (!start.Success)
        {
            return (start, null, false);
        }

        var deadline = DateTimeOffset.UtcNow + timeout;
        var delay = TimeSpan.FromMilliseconds(50);

        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var status = await this.GetStatusAsync(start.ExecutionId, ct).ConfigureAwait(false);
            if (status is not null && IsTerminal(status.State))
            {
                return (start, status, false);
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

    private StartResult OnStarted(Guid executionId)
    {
        // Terminal outcomes are recorded for every run by ExecutionMetricsRecorder (§9.3), not here —
        // recording them on the wait path too would double-count sync runs~
        // With clustering the run may execute on another node, which counts it (ExecutionMetricsRecorder)~
        if (!this.clustered)
        {
            this.metrics.RecordStarted();
        }

        return new StartResult(true, executionId, Array.Empty<string>());
    }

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
        IReadOnlyList<Workflow.Persistence.Models.NodeExecutionRecord> nodes)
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
