// <copyright file="ExecutionPlacementMessages.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Messages;

using MessagePack;
using Workflow.Engine.Serialization;

/// <summary>
/// Phase 4.4 — sent to the execution shard region: start this run on whichever node owns the
/// entity. It crosses nodes, so it is encoded by <see cref="WorkflowMessagePackSerializer"/> through
/// <see cref="WireValues"/> (input types kept), like <see cref="CreateWorkflowInstance"/>.
/// </summary>
/// <param name="ExecutionId">The run's id; also the entity id.</param>
/// <param name="Create">The create request, carrying the already resolved definition.</param>
public sealed record PlaceExecution(Guid ExecutionId, CreateWorkflowInstance Create) : IWorkflowMessage;

/// <summary>
/// The answer to a start that reached a node which is shutting down: nothing was started, and the same start can be
/// asked for again, with the same id. It works once the id's shard has moved to another node.
/// </summary>
/// <param name="ExecutionId">The execution id.</param>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record StartPostponed(Guid ExecutionId) : IWorkflowMessage;

/// <summary>The wire form of <see cref="PlaceExecution"/>.</summary>
/// <param name="ExecutionId">The execution id.</param>
/// <param name="Create">The create request in wire form.</param>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record PlaceExecutionWire(Guid ExecutionId, CreateWorkflowInstanceWire Create);

/// <summary>
/// Phase 4.4 — sent by the recovery coordinator: the owner of this execution is gone, take it over
/// (claim the ownership row from <paramref name="DeadOwner"/>), then resume it or fail it.
/// </summary>
/// <param name="ExecutionId">The execution id.</param>
/// <param name="DeadOwner">The owner string currently on the row (<c>host:port#uid</c>, or <c>released</c>).</param>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record RecoverExecution(Guid ExecutionId, string DeadOwner) : IWorkflowMessage;

/// <summary>
/// Take over a parked run that can go on: one of its waits has an answer, or its deadline has passed. Harmless when the run
/// isn't parked (any more): taking it is a compare-and-swap.
/// </summary>
/// <param name="ExecutionId">The execution id.</param>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record WakeExecution(Guid ExecutionId) : IWorkflowMessage;
