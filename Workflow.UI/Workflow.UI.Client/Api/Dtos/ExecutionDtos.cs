// <copyright file="ExecutionDtos.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.UI.Client.Api.Dtos;

using System;
using System.Collections.Generic;
using System.Text.Json;

/// <summary>⚡ Phase 3.3.a.0 — Body for <c>POST /api/v1/workflows/{id}/execute</c>~ ✨.</summary>
/// <param name="Inputs">Initial inputs (name → value).</param>
/// <param name="VariableWriteMode">Optional write mode (<c>execution</c>/<c>workflow</c>/<c>dual</c>).</param>
public sealed record StartExecutionRequest(
    Dictionary<string, JsonElement>? Inputs,
    string? VariableWriteMode = null);

/// <summary>⚡ Phase 3.3.a.0 — Response from starting an execution (mirrors <c>ExecutionStartedDto</c>)~ ✨.</summary>
/// <param name="ExecutionId">The new execution id.</param>
/// <param name="Status">A hint status.</param>
public sealed record ExecutionStartedDto(Guid ExecutionId, string Status);

/// <summary>⚡ Phase 3.3.a.0 — Full execution status (mirrors <c>ExecutionStatusDto</c>)~ ✨.</summary>
/// <param name="ExecutionId">The execution id.</param>
/// <param name="State">State string.</param>
/// <param name="Progress">Completion percentage.</param>
/// <param name="NodeStates">Per-node state (node id → state string).</param>
/// <param name="StartTime">Start time.</param>
/// <param name="EndTime">End time (if terminal).</param>
/// <param name="Error">Error (if failed).</param>
/// <param name="Outputs">Outputs (if complete).</param>
public sealed record ExecutionStatusDto(
    Guid ExecutionId,
    string State,
    int Progress,
    Dictionary<string, string> NodeStates,
    DateTimeOffset StartTime,
    DateTimeOffset? EndTime,
    string? Error,
    Dictionary<string, JsonElement>? Outputs);

/// <summary>⚡ Phase 3.3.a.0 — Execution list row (mirrors <c>ExecutionDto</c>)~ ✨.</summary>
/// <param name="ExecutionId">The execution id.</param>
/// <param name="WorkflowId">The workflow id.</param>
/// <param name="State">State string.</param>
/// <param name="StartedAt">Started timestamp.</param>
/// <param name="CompletedAt">Completed timestamp.</param>
/// <param name="TriggeredBy">Caller id / trigger source.</param>
/// <param name="Decision">How its last approval ended; null: it had none.</param>
public sealed record ExecutionDto(
    Guid ExecutionId,
    Guid WorkflowId,
    string State,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    string? TriggeredBy,
    string? Decision = null);

/// <summary>📊 Phase 3.5.0 — Persisted execution detail (mirrors <c>ExecutionDetailDto</c>)~ ✨.</summary>
/// <param name="ExecutionId">The execution id.</param>
/// <param name="WorkflowId">The owning workflow id.</param>
/// <param name="State">State string.</param>
/// <param name="StartedAt">Started timestamp.</param>
/// <param name="CompletedAt">Completed timestamp (if terminal).</param>
/// <param name="DurationMs">Total duration in ms (if terminal).</param>
/// <param name="Inputs">The execution inputs.</param>
/// <param name="Outputs">The execution outputs (if complete).</param>
/// <param name="Error">The error (if failed).</param>
/// <param name="TriggeredBy">Caller id / trigger source.</param>
/// <param name="WorkflowRevision">The workflow revision that ran (null: unknown).</param>
public sealed record ExecutionDetailDto(
    Guid ExecutionId,
    Guid WorkflowId,
    string State,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    double? DurationMs,
    Dictionary<string, JsonElement>? Inputs,
    Dictionary<string, JsonElement>? Outputs,
    string? Error,
    string? TriggeredBy,
    int? WorkflowRevision = null)
{
    /// <summary>Gets what the run waits for now, also while other branches work.</summary>
    public List<RunWaitDto>? Waits { get; init; }

    /// <summary>Gets how the last approval ended: approved, rejected, timedOut or replaced; null: it had none.</summary>
    public string? Decision { get; init; }
}

/// <summary>An open wait of a run.</summary>
/// <param name="NodeId">The waiting node.</param>
/// <param name="Since">Since when.</param>
/// <param name="Deadline">When it ends without an answer; null: never.</param>
/// <param name="Type">The wait's type; null: none.</param>
/// <param name="MayAnswer">Whether the user may answer it.</param>
/// <param name="Reason">Why not.</param>
/// <param name="Question">What an approval asks; null for a plain wait.</param>
/// <param name="Values">What an approval shows with it.</param>
/// <param name="IsApproval">Whether the answer has to say yes or no.</param>
/// <param name="Reference">An approval's own reference.</param>
public sealed record RunWaitDto(
    string NodeId,
    DateTimeOffset Since,
    DateTimeOffset? Deadline,
    string? Type = null,
    bool MayAnswer = false,
    string? Reason = null,
    string? Question = null,
    JsonElement? Values = null,
    bool IsApproval = false,
    string? Reference = null);

/// <summary>🌸 Phase 3.5.0 — Persisted node-execution record (mirrors <c>NodeExecutionRecordDto</c>)~ ✨.</summary>
/// <param name="NodeId">The node id.</param>
/// <param name="State">The node state string.</param>
/// <param name="StartedAt">Started timestamp.</param>
/// <param name="CompletedAt">Completed timestamp (if terminal).</param>
/// <param name="DurationMs">Node duration in ms.</param>
/// <param name="Inputs">The node inputs.</param>
/// <param name="Outputs">The node outputs.</param>
/// <param name="Error">The error (if failed).</param>
/// <param name="LoopId">The loop scope id, if any.</param>
/// <param name="LoopIteration">The 1-based loop iteration, if any.</param>
public sealed record NodeExecutionRecordDto(
    string NodeId,
    string State,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    double DurationMs,
    Dictionary<string, JsonElement>? Inputs,
    Dictionary<string, JsonElement>? Outputs,
    string? Error,
    string? LoopId,
    int? LoopIteration)
{
    /// <summary>🧯 Stage 7.8 — gets why the node was skipped, when it was (e.g. an earlier region stage failed).</summary>
    public string? SkipReason { get; init; }

    /// <summary>
    /// Gets the constructs a body node ran inside in short form, outermost first — e.g.
    /// <c>outer#2/inner#1</c> or <c>par[1]/tc:catch</c>; null at top level. (The server also sends
    /// the structured <c>scope</c>; the inspector only needs this.)
    /// </summary>
    public string? ScopePath { get; init; }
}
