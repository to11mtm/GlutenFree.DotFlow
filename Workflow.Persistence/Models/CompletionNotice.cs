// <copyright file="CompletionNotice.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Models;

using System.Text.Json;

/// <summary>Where the delivery of a <see cref="CompletionNotice"/> stands.</summary>
public enum CompletionNoticeState
{
    /// <summary>To be sent, for the first time or again.</summary>
    Waiting,

    /// <summary>The receiver confirmed it.</summary>
    Delivered,

    /// <summary>It was tried for too long. Only an administrator's retry sends it again.</summary>
    GivenUp,
}

/// <summary>A message to a configured endpoint that a run ended. There is one for each run that asked for it.</summary>
/// <param name="Id">The notice. The receiver may get it more than once and tells by this id.</param>
/// <param name="ExecutionId">The run.</param>
/// <param name="Endpoint">The name of the endpoint.</param>
/// <param name="Payload">What is sent, as JSON. Fixed when the run ended, so every attempt sends the same.</param>
/// <param name="State">Where it stands.</param>
/// <param name="CreatedAt">When the run's end was recorded.</param>
/// <param name="Since">Since when it is being tried: its creation, or the last retry by an administrator.</param>
/// <param name="Attempts">How often it was tried since then.</param>
/// <param name="NextAttemptAt">When it is due. While an attempt is under way: when that attempt is taken for dead.</param>
/// <param name="LastError">Why the last failed attempt failed.</param>
/// <param name="DeliveredAt">When the receiver confirmed it.</param>
/// <param name="Lease">Names the attempt that is under way.</param>
public sealed record CompletionNotice(
    Guid Id,
    Guid ExecutionId,
    string Endpoint,
    string Payload,
    CompletionNoticeState State,
    DateTimeOffset CreatedAt,
    DateTimeOffset Since,
    int Attempts,
    DateTimeOffset NextAttemptAt,
    string? LastError = null,
    DateTimeOffset? DeliveredAt = null,
    Guid? Lease = null)
{
    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web);

    /// <summary>Builds the notice of a run that just ended, due at once.</summary>
    /// <param name="run">The run's record, with its end.</param>
    /// <param name="endpoint">The endpoint the run was started with.</param>
    /// <returns>The notice.</returns>
    public static CompletionNotice For(ExecutionRecord run, string endpoint)
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        // No outputs: the receiver fetches them with its own permissions.
        var payload = JsonSerializer.Serialize(
            new
            {
                noticeId = id,
                executionId = run.ExecutionId,
                workflowId = run.WorkflowId,
                workflowRevision = run.WorkflowRevision,
                state = run.State.ToString(),
                correlationId = run.Request?.CorrelationId,
                startedAt = run.StartedAt,
                completedAt = run.CompletedAt,
                error = run.Error,
                outputsSaved = run.Outputs is not null,
            },
            PayloadJson);
        return new CompletionNotice(id, run.ExecutionId, endpoint, payload, CompletionNoticeState.Waiting, now, now, 0, now);
    }
}
