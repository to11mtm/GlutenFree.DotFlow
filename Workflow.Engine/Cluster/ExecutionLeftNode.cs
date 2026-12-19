// <copyright file="ExecutionLeftNode.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

/// <summary>
/// Phase 4.4 — published on this node's <c>EventStream</c> (never sent to another node) when a run stops
/// executing here without a terminal event: its row was released (the entity stopped, so recovery decides) or
/// ownership was lost to another node. Whoever ends the run publishes the terminal event elsewhere; this node
/// only needs to drop it from what it counts as running.
/// </summary>
/// <param name="ExecutionId">The execution.</param>
public sealed record ExecutionLeftNode(Guid ExecutionId);
