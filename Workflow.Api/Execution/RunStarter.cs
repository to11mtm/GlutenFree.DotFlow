// <copyright file="RunStarter.cs" company="GlutenFree">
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
using Workflow.Engine.Actors;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>
/// Starts runs, for the execution API and for webhooks alike: records the run as accepted, then asks the supervisor
/// to start it under that id. A run is never started without its record.
/// </summary>
internal sealed class RunStarter
{
    /// <summary>How long a start may take, repeats included.</summary>
    internal static readonly TimeSpan DefaultTimeLimit = TimeSpan.FromSeconds(15);

    /// <summary>How long to wait for an answer in a cluster before asking again.</summary>
    private static readonly TimeSpan DefaultAnswerLimit = TimeSpan.FromSeconds(4);

    private static readonly TimeSpan RepeatDelay = TimeSpan.FromMilliseconds(500);

    private readonly WorkflowSupervisorActorRef supervisor;
    private readonly IExecutionHistoryRepository? history;
    private readonly IWorkflowMetrics? metrics;
    private readonly bool clustered;
    private readonly ILogger logger;
    private readonly TimeSpan timeLimit;
    private readonly TimeSpan answerLimit;

    /// <summary>Initializes a new instance of the <see cref="RunStarter"/> class.</summary>
    /// <param name="supervisor">The supervisor.</param>
    /// <param name="history">Where runs are recorded; <c>null</c> when there is no store.</param>
    /// <param name="metrics">The metrics, if any.</param>
    /// <param name="clustered">Whether clustering is on; the executing node then counts the run, not this one.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="timeLimit">How long a start may take; the default is 15 seconds.</param>
    /// <param name="answerLimit">How long to wait for one answer in a cluster; the default is 4 seconds.</param>
    public RunStarter(
        WorkflowSupervisorActorRef supervisor,
        IExecutionHistoryRepository? history,
        IWorkflowMetrics? metrics,
        bool clustered,
        ILogger logger,
        TimeSpan? timeLimit = null,
        TimeSpan? answerLimit = null)
    {
        this.supervisor = supervisor;
        this.history = history;
        this.metrics = metrics;
        this.clustered = clustered;
        this.logger = logger;
        this.timeLimit = timeLimit ?? DefaultTimeLimit;

        // Within one process no message gets lost. Between nodes one can, while a shard moves away from a node that leaves.
        this.answerLimit = clustered ? answerLimit ?? DefaultAnswerLimit : Timeout.InfiniteTimeSpan;
    }

    /// <summary>Starts a run of <paramref name="definition"/>.</summary>
    /// <param name="definition">The definition as loaded for this request.</param>
    /// <param name="inputs">The inputs.</param>
    /// <param name="options">The start options.</param>
    /// <param name="revision">The revision to insist on; <c>null</c> runs the current one.</param>
    /// <param name="request">What the caller told about the run.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How it went; <c>null</c> when the request's key already has a run.</returns>
    public async Task<StartResult?> StartAsync(
        WorkflowDefinition definition,
        IReadOnlyDictionary<string, object?> inputs,
        ExecutionStartOptions? options,
        int? revision,
        RunRequest? request,
        CancellationToken ct)
    {
        var id = Guid.NewGuid();
        if (this.history is not null)
        {
            try
            {
                // Without the inputs: which of them are secret is known only once the executor has the stored variables.
                var accepted = await this.history.AcceptExecutionAsync(
                    new ExecutionRecord(
                        id,
                        definition.Id,
                        ExecutionState.Pending,
                        DateTimeOffset.UtcNow,
                        TriggeredBy: StartReference.CallerOf(options),
                        WorkflowRevision: definition.Revision,
                        Request: request),
                    ct).ConfigureAwait(false);
                if (!accepted && request?.Key is not null)
                {
                    return null;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                this.logger.LogError(ex, "Run of workflow {WorkflowId} refused: it could not be recorded", definition.Id);
                return Failed("The run could not be recorded, so it was not started. Try again later.") with { Unavailable = true };
            }
        }

        return await this.PlaceAsync(id, definition, inputs, options, revision, repeatable: request?.Key is not null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks the engine to start a run that is on record. Asking again for the same run is safe: only one executor
    /// can begin it.
    /// </summary>
    /// <param name="id">The run.</param>
    /// <param name="definition">The definition as loaded for this request.</param>
    /// <param name="inputs">The inputs.</param>
    /// <param name="options">The start options.</param>
    /// <param name="revision">The revision to insist on; <c>null</c> runs the current one.</param>
    /// <param name="repeatable">
    /// Whether the caller can repeat the request for this very run, with its idempotency key. Then an engine that doesn't
    /// answer in time doesn't end the run.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How it went.</returns>
    public async Task<StartResult> PlaceAsync(
        Guid id,
        WorkflowDefinition definition,
        IReadOnlyDictionary<string, object?> inputs,
        ExecutionStartOptions? options,
        int? revision,
        bool repeatable,
        CancellationToken ct)
    {
        var create = new CreateWorkflowInstance(
            definition.Id,
            definition,
            inputs.Aggregate(HashMap<string, object?>.Empty, (map, kv) => map.Add(kv.Key, kv.Value)),
            options,
            revision,
            id);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(this.timeLimit);
        var postponed = false;
        try
        {
            while (true)
            {
                IWorkflowMessage reply;
                try
                {
                    reply = await this.supervisor.ActorRef
                        .Ask<IWorkflowMessage>(create, this.answerLimit, limit.Token) // never the default, which is 5 s in Akka 1.6
                        .ConfigureAwait(false);
                }
                catch (AskTimeoutException)
                {
                    // Asked for twice, it is still one run.
                    this.logger.LogWarning("No answer yet to the start of run {ExecutionId}; asking again", id);
                    continue;
                }

                switch (reply)
                {
                    case WorkflowInstanceCreated created:
                        return this.Started(created.ExecutionId, created.AlreadyStarted);

                    case StartPostponed:
                        postponed = true;
                        await Task.Delay(RepeatDelay, limit.Token).ConfigureAwait(false);
                        postponed = false;
                        continue;

                    case WorkflowInstanceCreationFailed failed:
                        return await this.RefusedAsync(id, definition, inputs, Failed(failed.Errors.ToArray())).ConfigureAwait(false);

                    default:
                        return await this.RefusedAsync(id, definition, inputs, Failed($"Unexpected supervisor response: {reply.GetType().Name}")).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (postponed && !ct.IsCancellationRequested)
        {
            // Certainly not started, and nothing is wrong with it: the record stays pending. If nobody starts it
            // under this id, the clean-up of runs that never started ends it.
            this.logger.LogWarning("Run {ExecutionId} of workflow {WorkflowId} not started: the node it belongs to is shutting down", id, definition.Id);
            return Failed("The server is shutting down or restarting, so the run was not started. Try again.") with { Unavailable = true };
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            this.logger.LogError(ex, "Starting workflow {WorkflowId} took too long", definition.Id);
            if (repeatable && await this.IsPendingAsync(id).ConfigureAwait(false))
            {
                // The key stays with this run, so ending it would leave the caller with a run that can't be started. If
                // nobody asks again, the clean-up of runs that never started ends it.
                return Failed("The workflow engine did not respond in time. Send the same request again.") with { Unavailable = true };
            }

            return await this.RefusedAsync(id, definition, inputs, Failed("The workflow engine did not respond in time.") with { Unavailable = true }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.logger.LogError(ex, "Failed to start workflow {WorkflowId}", definition.Id);
            return await this.RefusedAsync(id, definition, inputs, Failed($"Failed to start execution: {ex.Message}")).ConfigureAwait(false);
        }
    }

    private static StartResult Failed(params string[] errors) => new(false, Guid.Empty, errors);

    private StartResult Started(Guid executionId, bool already = false)
    {
        // The end is counted for every run by ExecutionMetricsRecorder, never here. With clustering the run may
        // execute on another node, and that node counts the start too.
        if (!this.clustered && !already)
        {
            this.metrics?.RecordStarted();
        }

        return new StartResult(true, executionId, Array.Empty<string>());
    }

    // Also when nobody can tell: the run must not be ended then.
    private async Task<bool> IsPendingAsync(Guid id)
    {
        try
        {
            return this.history is not null
                && await this.history.GetExecutionSummaryAsync(id).ConfigureAwait(false) is not { State: not ExecutionState.Pending };
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Could not read run {ExecutionId}", id);
            return true;
        }
    }

    // The run gets an end, with the reason. Only from pending: when the engine merely answered too late, the run may
    // have begun, and then it is a started run. If not, an executor that shows up later finds the record ended.
    private async Task<StartResult> RefusedAsync(
        Guid id,
        WorkflowDefinition definition,
        IReadOnlyDictionary<string, object?> inputs,
        StartResult refused)
    {
        if (this.history is null)
        {
            return refused;
        }

        try
        {
            var reason = SecretRedactor.For(definition, inputs).Text(string.Join("; ", refused.Errors));
            var result = await this.history
                .EndExecutionAsync(id, ExecutionState.Failed, DateTimeOffset.UtcNow, reason, onlyFrom: ExecutionState.Pending)
                .ConfigureAwait(false);
            return result == EndExecutionResult.Unchanged ? this.Started(id) : refused;
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Could not record that run {ExecutionId} was refused; it is cleaned up later", id);
            return refused;
        }
    }
}
