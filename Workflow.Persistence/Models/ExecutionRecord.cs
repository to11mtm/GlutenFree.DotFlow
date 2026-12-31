// <copyright file="ExecutionRecord.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Models;

using Workflow.Core.Models;

/// <summary>
/// 📊 A persisted record of a workflow execution~ ✨
/// </summary>
/// <remarks>
/// <c>WorkflowRevision</c> is the workflow revision that ran; null when unknown. <c>BeginToken</c> names the executor
/// that began the run, so that repeating a begin whose answer was lost isn't taken for a second executor. <c>Outputs</c>
/// are a completed run's results as <c>{nodeId}.{port}</c>; null when there are none to show: the run didn't complete, or
/// they couldn't be saved. <c>Request</c> is what the caller told about the run; begin and end leave it as it was accepted.
/// </remarks>
public record ExecutionRecord(
    Guid ExecutionId,
    Guid WorkflowId,
    ExecutionState State,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt = null,
    IReadOnlyDictionary<string, object?>? Inputs = null,
    IReadOnlyDictionary<string, object?>? Outputs = null,
    string? Error = null,
    string? TriggeredBy = null,
    int? WorkflowRevision = null,
    Guid? BeginToken = null,
    RunRequest? Request = null)
{
    /// <summary>Gets how the run's last approval ended (<see cref="Abstractions.ApprovalDecisions"/>); <c>null</c>: it had none. Only stores that keep waits know it.</summary>
    public string? Decision { get; init; }
}

