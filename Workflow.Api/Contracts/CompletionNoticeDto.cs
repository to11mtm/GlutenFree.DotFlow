// <copyright file="CompletionNoticeDto.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Contracts;

using System;
using Workflow.Persistence.Models;

/// <summary>A completion notice, for administrators.</summary>
/// <param name="Id">The notice.</param>
/// <param name="ExecutionId">The run.</param>
/// <param name="Endpoint">The endpoint's name.</param>
/// <param name="State"><c>Waiting</c>, <c>Delivered</c> or <c>GivenUp</c>.</param>
/// <param name="CreatedAt">When the run's end was recorded.</param>
/// <param name="Attempts">How often it was tried, since the last retry by an administrator.</param>
/// <param name="NextAttemptAt">When it is tried again; null when it isn't.</param>
/// <param name="LastError">Why the last failed attempt failed.</param>
/// <param name="DeliveredAt">When the receiver confirmed it.</param>
public record CompletionNoticeDto(
    Guid Id,
    Guid ExecutionId,
    string Endpoint,
    string State,
    DateTimeOffset CreatedAt,
    int Attempts,
    DateTimeOffset? NextAttemptAt,
    string? LastError,
    DateTimeOffset? DeliveredAt)
{
    /// <summary>Projects a notice.</summary>
    /// <param name="n">The notice.</param>
    /// <returns>The DTO.</returns>
    public static CompletionNoticeDto From(CompletionNotice n) => new(
        n.Id,
        n.ExecutionId,
        n.Endpoint,
        n.State.ToString(),
        n.CreatedAt,
        n.Attempts,
        n.State == CompletionNoticeState.Waiting ? n.NextAttemptAt : null,
        n.LastError,
        n.DeliveredAt);
}
