// <copyright file="RealTimeClientEvent.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.RealTime;

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Workflow.Api.Contracts.RealTime;
using Workflow.Core.Models;
using Workflow.Engine.Messages;

/// <summary>
/// 📡 Phase 4.4 — one SignalR client event: the single place that turns an engine message into the
/// client contract, sends it to a hub client, and encodes/decodes it for the other cluster nodes.
/// Local and remote delivery share this, so a client sees the same event whichever node ran the work.
/// </summary>
/// <param name="ExecutionId">The execution the event belongs to.</param>
/// <param name="WorkflowId">The workflow, when known.</param>
/// <param name="Payload">The client-contract event.</param>
internal sealed record RealTimeClientEvent(Guid ExecutionId, Guid? WorkflowId, object Payload)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Gets the kind of <see cref="Payload"/>.</summary>
    public RealTimeEventKind Kind => this.Payload switch
    {
        ExecutionStartedEvent => RealTimeEventKind.ExecutionStarted,
        ExecutionCompletedEvent => RealTimeEventKind.ExecutionCompleted,
        ExecutionFailedEvent => RealTimeEventKind.ExecutionFailed,
        ExecutionCancelledEvent => RealTimeEventKind.ExecutionCancelled,
        NodeStartedEvent => RealTimeEventKind.NodeStarted,
        NodeCompletedEvent => RealTimeEventKind.NodeCompleted,
        NodeFailedEvent => RealTimeEventKind.NodeFailed,
        ExecutionProgressEvent => RealTimeEventKind.ExecutionProgress,
        StreamProgressEvent => RealTimeEventKind.StreamProgress,
        NodeWaitingEvent => RealTimeEventKind.NodeWaiting,
        ExecutionWaitingEvent => RealTimeEventKind.ExecutionWaiting,
        ExecutionContinuedEvent => RealTimeEventKind.ExecutionContinued,
        _ => throw new InvalidOperationException($"Unknown client event {this.Payload.GetType().Name}."),
    };

    /// <summary>
    /// Maps an engine message to its client event; <see langword="null"/> for messages that aren't
    /// client events (non-start state transitions arrive as the terminal events instead).
    /// </summary>
    /// <param name="message">The engine message from the EventStream.</param>
    /// <param name="now">The time stamped on events that carry no time of their own.</param>
    /// <returns>The event, with no workflow id yet (see <see cref="WithWorkflow"/>).</returns>
    public static RealTimeClientEvent? From(object message, DateTimeOffset now)
    {
        switch (message)
        {
            case ExecutionStateChanged e when e.NewState == ExecutionState.Running && e.OldState == ExecutionState.Pending:
                return new(e.ExecutionId, null, new ExecutionStartedEvent(e.ExecutionId, null, e.Timestamp));

            case ExecutionStateChanged e when e.NewState == ExecutionState.Waiting && e.OldState == ExecutionState.Running:
                return new(e.ExecutionId, null, new ExecutionWaitingEvent(e.ExecutionId, null, e.Timestamp));

            case ExecutionStateChanged e when e.NewState == ExecutionState.Running && e.OldState == ExecutionState.Waiting:
                return new(e.ExecutionId, null, new ExecutionContinuedEvent(e.ExecutionId, null, e.Timestamp));

            case WorkflowCompleted e:
                return new(e.ExecutionId, null, new ExecutionCompletedEvent(e.ExecutionId, null, e.Duration.TotalMilliseconds, now));

            case WorkflowFailed e when e.Cancelled:
                // 🛑 A user cancel is its own event, so clients needn't parse the error text~
                return new(e.ExecutionId, null, new ExecutionCancelledEvent(e.ExecutionId, null, e.Error?.Message ?? "Execution cancelled", e.Duration.TotalMilliseconds, now));

            case WorkflowFailed e:
                return new(e.ExecutionId, null, new ExecutionFailedEvent(e.ExecutionId, null, e.Error?.Message ?? "Execution failed", e.Duration.TotalMilliseconds, now));

            case NodeStateChanged e when e.NewState == NodeExecutionState.Running:
                return new(e.ExecutionId, null, new NodeStartedEvent(e.ExecutionId, e.NodeId, e.Timestamp));

            case NodeStateChanged e when e.NewState == NodeExecutionState.Waiting:
                return new(e.ExecutionId, null, new NodeWaitingEvent(e.ExecutionId, e.NodeId, e.Timestamp));

            case NodeExecutionCompleted e:
                return new(e.ExecutionId, null, new NodeCompletedEvent(e.ExecutionId, e.NodeId, e.Duration.TotalMilliseconds, now));

            case NodeExecutionFailed e:
                return new(e.ExecutionId, null, new NodeFailedEvent(e.ExecutionId, e.NodeId, e.Error?.Message ?? "Node failed", e.Duration.TotalMilliseconds, now));

            case ProgressUpdate e:
            {
                string? current = null;
                e.CurrentNode.IfSome(x => current = x);
                return new(e.ExecutionId, null, new ExecutionProgressEvent(e.ExecutionId, e.Percentage, current, e.CompletedNodes, e.TotalNodes, now));
            }

            case StreamRegionProgress e:
            {
                // 📡 Stage 7.6 — live per-stage item counts while a streaming region runs, then a
                // final one with Completed = true~
                var counts = new Dictionary<string, long>(e.ItemCounts, StringComparer.Ordinal);
                return new(e.ExecutionId, null, new StreamProgressEvent(e.ExecutionId, e.RegionIndex, counts, e.Duration.TotalMilliseconds, e.Completed, now));
            }

            default:
                return null;
        }
    }

    /// <summary>Decodes an envelope from another node; <see langword="null"/> for a kind or payload this node doesn't understand.</summary>
    /// <param name="envelope">The envelope.</param>
    /// <returns>The event, or <see langword="null"/>.</returns>
    public static RealTimeClientEvent? From(RealTimeEventEnvelope envelope)
    {
        object? payload = envelope.Kind switch
        {
            RealTimeEventKind.ExecutionStarted => JsonSerializer.Deserialize<ExecutionStartedEvent>(envelope.Json, Json),
            RealTimeEventKind.ExecutionCompleted => JsonSerializer.Deserialize<ExecutionCompletedEvent>(envelope.Json, Json),
            RealTimeEventKind.ExecutionFailed => JsonSerializer.Deserialize<ExecutionFailedEvent>(envelope.Json, Json),
            RealTimeEventKind.ExecutionCancelled => JsonSerializer.Deserialize<ExecutionCancelledEvent>(envelope.Json, Json),
            RealTimeEventKind.NodeStarted => JsonSerializer.Deserialize<NodeStartedEvent>(envelope.Json, Json),
            RealTimeEventKind.NodeCompleted => JsonSerializer.Deserialize<NodeCompletedEvent>(envelope.Json, Json),
            RealTimeEventKind.NodeFailed => JsonSerializer.Deserialize<NodeFailedEvent>(envelope.Json, Json),
            RealTimeEventKind.ExecutionProgress => JsonSerializer.Deserialize<ExecutionProgressEvent>(envelope.Json, Json),
            RealTimeEventKind.StreamProgress => JsonSerializer.Deserialize<StreamProgressEvent>(envelope.Json, Json),
            RealTimeEventKind.NodeWaiting => JsonSerializer.Deserialize<NodeWaitingEvent>(envelope.Json, Json),
            RealTimeEventKind.ExecutionWaiting => JsonSerializer.Deserialize<ExecutionWaitingEvent>(envelope.Json, Json),
            RealTimeEventKind.ExecutionContinued => JsonSerializer.Deserialize<ExecutionContinuedEvent>(envelope.Json, Json),
            _ => null,
        };

        return payload is null ? null : new(envelope.ExecutionId, envelope.WorkflowId, payload);
    }

    /// <summary>Returns this event with the workflow id filled in (and in the payloads that carry one).</summary>
    /// <param name="workflowId">The workflow, when known.</param>
    /// <returns>The event.</returns>
    public RealTimeClientEvent WithWorkflow(Guid? workflowId) => this with
    {
        WorkflowId = workflowId,
        Payload = this.Payload switch
        {
            ExecutionStartedEvent p => p with { WorkflowId = workflowId },
            ExecutionCompletedEvent p => p with { WorkflowId = workflowId },
            ExecutionFailedEvent p => p with { WorkflowId = workflowId },
            ExecutionCancelledEvent p => p with { WorkflowId = workflowId },
            ExecutionWaitingEvent p => p with { WorkflowId = workflowId },
            ExecutionContinuedEvent p => p with { WorkflowId = workflowId },
            _ => this.Payload,
        },
    };

    /// <summary>Gets a value indicating whether this ends the run.</summary>
    public bool IsTerminal => this.Payload is ExecutionCompletedEvent or ExecutionFailedEvent or ExecutionCancelledEvent;

    /// <summary>Sends the event to a hub client.</summary>
    /// <param name="client">The clients to send to.</param>
    /// <returns>A task.</returns>
    public Task SendAsync(IWorkflowHubClient client) => this.Payload switch
    {
        ExecutionStartedEvent p => client.ExecutionStarted(p),
        ExecutionCompletedEvent p => client.ExecutionCompleted(p),
        ExecutionFailedEvent p => client.ExecutionFailed(p),
        ExecutionCancelledEvent p => client.ExecutionCancelled(p),
        NodeStartedEvent p => client.NodeStarted(p),
        NodeCompletedEvent p => client.NodeCompleted(p),
        NodeFailedEvent p => client.NodeFailed(p),
        ExecutionProgressEvent p => client.ExecutionProgress(p),
        StreamProgressEvent p => client.StreamProgress(p),
        NodeWaitingEvent p => client.NodeWaiting(p),
        ExecutionWaitingEvent p => client.ExecutionWaiting(p),
        ExecutionContinuedEvent p => client.ExecutionContinued(p),
        _ => Task.CompletedTask,
    };

    /// <summary>Builds the envelope that carries this event to the other nodes.</summary>
    /// <returns>The envelope.</returns>
    public RealTimeEventEnvelope ToEnvelope()
        => new(this.ExecutionId, this.WorkflowId, this.Kind, JsonSerializer.SerializeToUtf8Bytes(this.Payload, this.Payload.GetType(), Json));
}
