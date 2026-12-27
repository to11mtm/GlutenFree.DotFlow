// <copyright file="RealTimeEvents.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Contracts.RealTime;

using System;
using System.Collections.Generic;

/*
 * 📡 Phase 3.2 — Client-facing real-time event contracts. Plain, serializable records (no
 * LanguageExt leakage); SignalR's JSON protocol camelCases them on the wire~ ✨
 *
 * CopilotNote: These are SUMMARY payloads (Q6) — ids, timings, status, error, progress.
 * Large outputs/variables are intentionally omitted; clients fetch them via
 * GET /api/v1/executions/{id} when needed.
 */

/// <summary>🚀 An execution began running.</summary>
/// <param name="ExecutionId">The execution id.</param>
/// <param name="WorkflowId">The owning workflow id (null when it can't be resolved).</param>
/// <param name="Timestamp">When the transition occurred.</param>
public sealed record ExecutionStartedEvent(Guid ExecutionId, Guid? WorkflowId, DateTimeOffset Timestamp);

/// <summary>🎊 An execution completed successfully.</summary>
/// <param name="ExecutionId">The execution id.</param>
/// <param name="WorkflowId">The owning workflow id (null when unresolved).</param>
/// <param name="DurationMs">Total execution time in milliseconds.</param>
/// <param name="Timestamp">When completion occurred.</param>
public sealed record ExecutionCompletedEvent(Guid ExecutionId, Guid? WorkflowId, double DurationMs, DateTimeOffset Timestamp);

/// <summary>😿 An execution failed.</summary>
/// <param name="ExecutionId">The execution id.</param>
/// <param name="WorkflowId">The owning workflow id (null when unresolved).</param>
/// <param name="Error">The failure message.</param>
/// <param name="DurationMs">Time before failure in milliseconds.</param>
/// <param name="Timestamp">When failure occurred.</param>
public sealed record ExecutionFailedEvent(Guid ExecutionId, Guid? WorkflowId, string Error, double DurationMs, DateTimeOffset Timestamp);

/// <summary>🛑 An execution was cancelled by a user (until this event, cancels arrived as <c>ExecutionFailed</c>).</summary>
/// <param name="ExecutionId">The execution id.</param>
/// <param name="WorkflowId">The workflow id, when known.</param>
/// <param name="Reason">Why (e.g. "Workflow execution was cancelled").</param>
/// <param name="DurationMs">How long it ran before it was cancelled, in milliseconds.</param>
/// <param name="Timestamp">When it was cancelled.</param>
public sealed record ExecutionCancelledEvent(Guid ExecutionId, Guid? WorkflowId, string Reason, double DurationMs, DateTimeOffset Timestamp);

/// <summary>⚡ A node began executing.</summary>
/// <param name="ExecutionId">The parent execution id.</param>
/// <param name="NodeId">The node id.</param>
/// <param name="Timestamp">When the node started.</param>
public sealed record NodeStartedEvent(Guid ExecutionId, string NodeId, DateTimeOffset Timestamp);

/// <summary>✅ A node completed.</summary>
/// <param name="ExecutionId">The parent execution id.</param>
/// <param name="NodeId">The node id.</param>
/// <param name="DurationMs">Node execution time in milliseconds.</param>
/// <param name="Timestamp">When the node completed.</param>
public sealed record NodeCompletedEvent(Guid ExecutionId, string NodeId, double DurationMs, DateTimeOffset Timestamp);

/// <summary>⚠️ A node failed.</summary>
/// <param name="ExecutionId">The parent execution id.</param>
/// <param name="NodeId">The node id.</param>
/// <param name="Error">The failure message.</param>
/// <param name="DurationMs">Time before failure in milliseconds.</param>
/// <param name="Timestamp">When the node failed.</param>
public sealed record NodeFailedEvent(Guid ExecutionId, string NodeId, string Error, double DurationMs, DateTimeOffset Timestamp);

/// <summary>A node began to wait for an answer or a deadline. <see cref="NodeCompletedEvent"/> follows when the wait is over.</summary>
/// <param name="ExecutionId">The parent execution id.</param>
/// <param name="NodeId">The node id.</param>
/// <param name="Timestamp">When the wait began.</param>
public sealed record NodeWaitingEvent(Guid ExecutionId, string NodeId, DateTimeOffset Timestamp);

/// <summary>An execution has nothing but waits left. It can take weeks until <see cref="ExecutionContinuedEvent"/>.</summary>
/// <param name="ExecutionId">The execution id.</param>
/// <param name="WorkflowId">The owning workflow id (null when unresolved).</param>
/// <param name="Timestamp">When it was put aside.</param>
public sealed record ExecutionWaitingEvent(Guid ExecutionId, Guid? WorkflowId, DateTimeOffset Timestamp);

/// <summary>An execution goes on after a wait. It isn't a second start.</summary>
/// <param name="ExecutionId">The execution id.</param>
/// <param name="WorkflowId">The owning workflow id (null when unresolved).</param>
/// <param name="Timestamp">When it went on.</param>
public sealed record ExecutionContinuedEvent(Guid ExecutionId, Guid? WorkflowId, DateTimeOffset Timestamp);

/// <summary>💫 A progress update for an execution.</summary>
/// <param name="ExecutionId">The execution id.</param>
/// <param name="Percentage">Completion percentage (0-100).</param>
/// <param name="CurrentNode">The node currently executing (null when idle).</param>
/// <param name="CompletedNodes">Number of nodes completed.</param>
/// <param name="TotalNodes">Total number of nodes.</param>
/// <param name="Timestamp">When the update occurred.</param>
public sealed record ExecutionProgressEvent(Guid ExecutionId, int Percentage, string? CurrentNode, int CompletedNodes, int TotalNodes, DateTimeOffset Timestamp);

/// <summary>📡 Stage 7.6 — item counts for a streaming region, live or final.</summary>
/// <param name="ExecutionId">The execution id.</param>
/// <param name="RegionIndex">Which streaming region of the workflow.</param>
/// <param name="ItemCounts">Items each stage (node id) has emitted so far.</param>
/// <param name="ElapsedMs">Time since the region started, in milliseconds.</param>
/// <param name="Completed">False while it runs; true for the final counts.</param>
/// <param name="Timestamp">When the counts were taken.</param>
public sealed record StreamProgressEvent(Guid ExecutionId, int RegionIndex, IReadOnlyDictionary<string, long> ItemCounts, double ElapsedMs, bool Completed, DateTimeOffset Timestamp);

/// <summary>
/// 📸 A point-in-time status snapshot pushed to a client immediately after it subscribes to an
/// execution, so late subscribers aren't blank until the next live event~ ✨.
/// </summary>
/// <param name="ExecutionId">The execution id.</param>
/// <param name="State">The current state.</param>
/// <param name="Progress">Completion percentage (0-100).</param>
/// <param name="NodeStates">Per-node state (name → state string).</param>
/// <param name="EndTime">When the execution finished (if terminal).</param>
/// <param name="Error">The error message, if failed.</param>
public sealed record ExecutionSnapshotEvent(
    Guid ExecutionId,
    string State,
    int Progress,
    IReadOnlyDictionary<string, string> NodeStates,
    DateTimeOffset? EndTime,
    string? Error);
