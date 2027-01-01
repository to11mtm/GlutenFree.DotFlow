// <copyright file="WaitContracts.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Contracts;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Workflow.Persistence.Abstractions;

/// <summary>A wait that can be answered.</summary>
/// <param name="ExecutionId">The run.</param>
/// <param name="WorkflowId">Its workflow.</param>
/// <param name="NodeId">The waiting node.</param>
/// <param name="Type">The wait's type; null: none.</param>
/// <param name="Since">Since when.</param>
/// <param name="Deadline">When it ends without an answer; null: never.</param>
/// <param name="CorrelationId">The caller's own reference to the run.</param>
/// <param name="MayAnswer">Whether whoever asks may answer it now.</param>
/// <param name="Reason">Why not.</param>
/// <param name="Question">What an approval asks; null for a plain wait.</param>
/// <param name="Values">What an approval shows with it.</param>
/// <param name="IsApproval">Whether the answer has to say yes or no.</param>
/// <param name="Reference">An approval's own reference.</param>
public sealed record WaitDto(
    Guid ExecutionId,
    Guid WorkflowId,
    string NodeId,
    string? Type,
    DateTimeOffset Since,
    DateTimeOffset? Deadline,
    string? CorrelationId,
    bool MayAnswer,
    string? Reason,
    string? Question,
    JsonElement? Values,
    bool IsApproval,
    string? Reference);

/// <summary>A type of waits.</summary>
/// <param name="Id">Its name.</param>
/// <param name="DisplayName">What people see; null: the name.</param>
/// <param name="Roles">The roles that may answer.</param>
/// <param name="Callers">The callers that may answer.</param>
/// <param name="Ways">The ways an answer can come.</param>
/// <param name="Locked">Whether the server's settings define it.</param>
/// <param name="OpenWaits">How many waits use it now.</param>
/// <param name="Replaces">Whether a new approval replaces an older one with the same own reference.</param>
/// <param name="Answers">How messages answer its waits.</param>
public sealed record WaitTypeDto(
    string Id,
    string? DisplayName,
    IReadOnlyList<string> Roles,
    IReadOnlyList<string> Callers,
    IReadOnlyList<string> Ways,
    bool Locked,
    int OpenWaits,
    bool Replaces,
    IReadOnlyList<AnswerRule> Answers)
{
    /// <summary>Makes the DTO.</summary>
    /// <param name="type">The type.</param>
    /// <param name="openWaits">How many waits use it.</param>
    /// <returns>The DTO.</returns>
    public static WaitTypeDto From(WaitType type, int openWaits)
    {
        IReadOnlyList<string> Of(string kind) => type.Responders.Where(r => r.Kind == kind).Select(r => r.Value).ToList();
        return new(type.Id, type.DisplayName, Of(WaitResponderKinds.Role), Of(WaitResponderKinds.Caller), type.Ways, type.FromSettings, openWaits, type.Replaces, type.Answers);
    }
}
