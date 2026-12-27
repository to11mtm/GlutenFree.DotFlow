// <copyright file="RealTimeEventEnvelope.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Messages;

using System;
using MessagePack;

/// <summary>
/// Phase 4.4 — the client events a run raises. A closed set: a receiving node decodes an envelope
/// with a fixed switch on this value and ignores anything it doesn't know. The numbers go on the
/// wire, so never reorder or reuse them.
/// </summary>
public enum RealTimeEventKind
{
    /// <summary>Not a kind; never sent.</summary>
    None = 0,

    /// <summary>An execution started running.</summary>
    ExecutionStarted = 1,

    /// <summary>An execution completed.</summary>
    ExecutionCompleted = 2,

    /// <summary>An execution failed.</summary>
    ExecutionFailed = 3,

    /// <summary>An execution was cancelled.</summary>
    ExecutionCancelled = 4,

    /// <summary>A node started.</summary>
    NodeStarted = 5,

    /// <summary>A node completed.</summary>
    NodeCompleted = 6,

    /// <summary>A node failed.</summary>
    NodeFailed = 7,

    /// <summary>Overall execution progress.</summary>
    ExecutionProgress = 8,

    /// <summary>Live or final stream-region item counts.</summary>
    StreamProgress = 9,

    /// <summary>A node began to wait for an answer or a deadline.</summary>
    NodeWaiting = 10,

    /// <summary>An execution has only waits left and was put aside.</summary>
    ExecutionWaiting = 11,

    /// <summary>An execution goes on after a wait.</summary>
    ExecutionContinued = 12,
}

/// <summary>
/// Phase 4.4 — a real-time client event on its way to the other nodes' SignalR clients. It holds
/// the finished client-contract event as UTF-8 JSON (already redacted, no outputs), never the raw
/// engine message. No type names go on the wire; the receiver picks the type from <see cref="Kind"/>.
/// </summary>
/// <param name="ExecutionId">The execution the event belongs to.</param>
/// <param name="WorkflowId">The workflow, resolved by the node that raised the event; <see langword="null"/> when unknown.</param>
/// <param name="Kind">Which client event <paramref name="Json"/> holds.</param>
/// <param name="Json">The client event as UTF-8 JSON.</param>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record RealTimeEventEnvelope(
    Guid ExecutionId,
    Guid? WorkflowId,
    RealTimeEventKind Kind,
    byte[] Json) : IWorkflowMessage;
