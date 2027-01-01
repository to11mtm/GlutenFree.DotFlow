// <copyright file="MessageSourceContracts.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Contracts;

using System;
using System.Collections.Generic;
using System.Text.Json;

/// <summary>A message source.</summary>
/// <param name="Id">Its name.</param>
/// <param name="Kind">What it is: webhook.</param>
/// <param name="Signature">How its messages are signed; null: the settings can't be read any more.</param>
/// <param name="IdFrom">Where the sender's id of a message is, if the source says so itself.</param>
/// <param name="Enabled">Whether its messages are taken.</param>
/// <param name="Workflows">The workflows it may start; null: all.</param>
/// <param name="Locked">Whether the server's settings define it.</param>
/// <param name="Address">Where messages are sent; only the path when the server doesn't know its own address.</param>
/// <param name="UsedByWorkflows">The workflows that its messages start.</param>
/// <param name="UsedByTypes">The types of waits that its messages answer.</param>
/// <param name="SetAside">How many messages wait for somebody to look at them.</param>
public sealed record MessageSourceDto(
    string Id,
    string Kind,
    string? Signature,
    string? IdFrom,
    bool Enabled,
    IReadOnlyList<Guid>? Workflows,
    bool Locked,
    string Address,
    IReadOnlyList<MessageSourceWorkflowDto> UsedByWorkflows,
    IReadOnlyList<string> UsedByTypes,
    int SetAside);

/// <summary>A workflow that uses a source.</summary>
/// <param name="Id">Its id.</param>
/// <param name="Name">Its name.</param>
public sealed record MessageSourceWorkflowDto(Guid Id, string Name);

/// <summary>A message that came.</summary>
/// <param name="Id">Our id of it.</param>
/// <param name="MessageId">The sender's id.</param>
/// <param name="ReceivedAt">When it came.</param>
/// <param name="Outcome">started, answered, repeated, tooLate, ignored or setAside.</param>
/// <param name="Detail">More about that.</param>
/// <param name="Body">What was sent; null when it can't be read any more.</param>
/// <param name="Headers">The headers, without signatures and keys.</param>
/// <param name="Query">The query.</param>
public sealed record SourceMessageDto(
    Guid Id,
    string? MessageId,
    DateTimeOffset ReceivedAt,
    string Outcome,
    string? Detail,
    JsonElement? Body,
    IReadOnlyDictionary<string, string>? Headers,
    IReadOnlyDictionary<string, string>? Query);

/// <summary>A message to try.</summary>
/// <param name="Body">The body.</param>
/// <param name="Headers">The headers.</param>
/// <param name="Query">The query.</param>
public sealed record TryMessageRequest(JsonElement Body, Dictionary<string, string>? Headers = null, Dictionary<string, string>? Query = null);

/// <summary>What a message would do. Nothing was done.</summary>
/// <param name="MessageId">The sender's id that was found.</param>
/// <param name="Problem">Why it would be set aside; null: it wouldn't.</param>
/// <param name="Rules">What each rule makes of it.</param>
public sealed record TryMessageResponse(string? MessageId, string? Problem, IReadOnlyList<TriedRuleDto> Rules);

/// <summary>What a rule makes of a message.</summary>
/// <param name="Kind">start or answer.</param>
/// <param name="Target">The workflow's id, or the type.</param>
/// <param name="Name">What people see.</param>
/// <param name="Fits">Whether the message is for it.</param>
/// <param name="Problem">Why it can't be used.</param>
/// <param name="Reference">The reference of an answer.</param>
/// <param name="ExecutionId">The run that it would answer.</param>
/// <param name="Approved">Whether that would be a yes; null for a start, or when it says neither.</param>
public sealed record TriedRuleDto(string Kind, string Target, string Name, bool Fits, string? Problem, string? Reference, Guid? ExecutionId, bool? Approved);
