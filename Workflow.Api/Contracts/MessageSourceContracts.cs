// <copyright file="MessageSourceContracts.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Contracts;

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>A message source.</summary>
/// <param name="Id">Its name.</param>
/// <param name="Kind">What it is, such as webhook or nats.</param>
/// <param name="Enabled">Whether its messages are taken.</param>
/// <param name="Workflows">The workflows it may start; null: all.</param>
/// <param name="Locked">Whether the server's settings define it.</param>
/// <param name="Address">Where messages are sent; only the path when the server doesn't know its own address; null: DotFlow gets them itself.</param>
/// <param name="UsedByWorkflows">The workflows that its messages start.</param>
/// <param name="UsedByTypes">The types of waits that its messages answer.</param>
/// <param name="SetAside">How many messages wait for somebody to look at them.</param>
public sealed record MessageSourceDto(
    string Id,
    string Kind,
    bool Enabled,
    IReadOnlyList<Guid>? Workflows,
    bool Locked,
    string? Address,
    IReadOnlyList<MessageSourceWorkflowDto> UsedByWorkflows,
    IReadOnlyList<string> UsedByTypes,
    int SetAside)
{
    /// <summary>Gets a value indicating whether its settings can't be decrypted any more, so that it doesn't work.</summary>
    public bool Unreadable { get; init; }

    /// <summary>Gets how it is doing on the server that answered; null: nothing is listened to.</summary>
    public ReceiverStateDto? Receiver { get; init; }

    /// <summary>Gets the settings of its kind, such as signature or subject, without secrets. They stand beside the others.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Settings { get; init; } = new();
}

/// <summary>How a source that is listened to is doing, on one server.</summary>
/// <param name="State">connecting, listening, waiting (for the next attempt) or stopped (until a setting changes).</param>
/// <param name="Since">Since when.</param>
/// <param name="Problem">Why it isn't listening.</param>
/// <param name="LastMessageAt">When the last message came to this server since it started.</param>
public sealed record ReceiverStateDto(string State, DateTimeOffset Since, string? Problem, DateTimeOffset? LastMessageAt);

/// <summary>A connection to a message broker. Its credentials are never given out.</summary>
/// <param name="Id">Its name.</param>
/// <param name="Kind">What it is, such as nats.</param>
/// <param name="Locked">Whether the server's settings define it.</param>
public sealed record MessageConnectionDto(string Id, string Kind, bool Locked)
{
    /// <summary>Gets a value indicating whether its settings can't be decrypted any more, so that it doesn't work.</summary>
    public bool Unreadable { get; init; }

    /// <summary>Gets the workflows that may ask through it; null: all, or the caller is no administrator.</summary>
    public IReadOnlyList<Guid>? Workflows { get; init; }

    /// <summary>Gets the sources whose messages come through it. Only for administrators who ask with <c>use=true</c>.</summary>
    public IReadOnlyList<string>? UsedBySources { get; init; }

    /// <summary>Gets the workflows with an approval that asks through it. Only for administrators who ask with <c>use=true</c>.</summary>
    public IReadOnlyList<MessageSourceWorkflowDto>? UsedByWorkflows { get; init; }

    /// <summary>Gets the settings of its kind, without secrets. Only for administrators. They stand beside the others.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Settings { get; init; } = new();
}

/// <summary>What came of trying a connection.</summary>
/// <param name="Works">Whether it works.</param>
/// <param name="Detail">What was found, or what is wrong.</param>
public sealed record TestedConnectionDto(bool Works, string Detail);

/// <summary>The kinds of sources and connections that the server has.</summary>
/// <param name="Sources">The kinds of sources.</param>
/// <param name="Connections">The kinds of connections.</param>
public sealed record MessageKindsDto(IReadOnlyList<MessageKindDto> Sources, IReadOnlyList<MessageKindDto> Connections);

/// <summary>A kind of source or connection.</summary>
/// <param name="Kind">Its name.</param>
/// <param name="Label">What people see.</param>
/// <param name="Help">What people should know about it.</param>
/// <param name="Received">Whether DotFlow gets the messages itself. Otherwise they are sent to an address.</param>
/// <param name="ConnectionKind">The kind of connection that it needs; null: none.</param>
/// <param name="Fields">Its settings.</param>
public sealed record MessageKindDto(string Kind, string Label, string? Help, bool Received, string? ConnectionKind, IReadOnlyList<Workflow.Messaging.KindField> Fields);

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
/// <param name="Id">The id that the broker knew it by, for one that came before.</param>
public sealed record TryMessageRequest(JsonElement Body, Dictionary<string, string>? Headers = null, Dictionary<string, string>? Query = null, string? Id = null);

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
