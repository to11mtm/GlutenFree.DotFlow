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
/// <param name="ExecutionId">The id the supervisor generated; also the entity id.</param>
/// <param name="Create">The create request, carrying the already resolved definition.</param>
/// <param name="Hops">
/// How many times a draining node passed it on (with a new id) to land on another shard. After
/// <see cref="MaxHops"/> the cluster is taken to be shutting down and the run is refused.
/// </param>
public sealed record PlaceExecution(Guid ExecutionId, CreateWorkflowInstance Create, int Hops = 0) : IWorkflowMessage
{
    /// <summary>The most times a run is passed on before it is refused.</summary>
    public const int MaxHops = 10;
}

/// <summary>The wire form of <see cref="PlaceExecution"/>.</summary>
/// <param name="ExecutionId">The execution id.</param>
/// <param name="Create">The create request in wire form.</param>
/// <param name="Hops">The hop count.</param>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record PlaceExecutionWire(Guid ExecutionId, CreateWorkflowInstanceWire Create, int Hops = 0);

/// <summary>
/// Phase 4.4 — sent by the recovery coordinator: the owner of this execution is gone, take it over
/// (claim the ownership row from <paramref name="DeadOwner"/>), then resume it or fail it.
/// </summary>
/// <param name="ExecutionId">The execution id.</param>
/// <param name="DeadOwner">The owner string currently on the row (<c>host:port#uid</c>, or <c>released</c>).</param>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record RecoverExecution(Guid ExecutionId, string DeadOwner) : IWorkflowMessage;
