// <copyright file="NodeState.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Models;

using Workflow.Core.Models;

/// <summary>How one run of a node went: a <see cref="NodeExecutionRecord"/> without what went in and came out.</summary>
/// <param name="NodeId">The node.</param>
/// <param name="State">Its state.</param>
/// <param name="StartedAt">When it started.</param>
/// <param name="CompletedAt">When it was over.</param>
public sealed record NodeState(string NodeId, NodeExecutionState State, DateTimeOffset StartedAt, DateTimeOffset? CompletedAt);
