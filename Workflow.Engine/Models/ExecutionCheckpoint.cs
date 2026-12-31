// <copyright file="ExecutionCheckpoint.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Models;

using Workflow.Core.Models;
using Workflow.Engine.Messages;

/// <summary>
/// Everything needed to continue a resumable execution on another node (docs/architecture/plans/10-clustering.md).
/// Contains secrets in clear text: encrypt it before storing it.
/// </summary>
public sealed record ExecutionCheckpoint
{
    /// <summary>
    /// The newest format. Bump it when the shape or meaning changes, and keep reading every older one: a run can wait
    /// longer than a release lasts (docs/architecture/plans/14-durable-wait.md). Newer versions are not resumed.
    /// </summary>
    public const int CurrentVersion = 2;

    /// <summary>
    /// The version of this object, not of the bytes it came from: older formats are converted when they are read, and
    /// the oldest one that can hold the checkpoint is written.
    /// </summary>
    public int Version { get; init; } = CurrentVersion;

    public required Guid ExecutionId { get; init; }

    /// <summary>Increases with every checkpoint of the execution, also across resumes.</summary>
    public required long Sequence { get; init; }

    public required WorkflowDefinition Definition { get; init; }

    public required IReadOnlyDictionary<string, object?> Inputs { get; init; }

    public ExecutionStartOptions? StartOptions { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public required IReadOnlyDictionary<string, object?> Variables { get; init; }

    public required IReadOnlyList<string> CompletedNodes { get; init; }

    public required IReadOnlyList<string> FailedNodes { get; init; }

    public required IReadOnlyList<string> SkippedNodes { get; init; }

    public required IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> NodeOutputs { get; init; }

    /// <summary>Indexes into <see cref="WorkflowDefinition.Connections"/>.</summary>
    public required IReadOnlyList<int> InactiveEdges { get; init; }

    /// <summary>Nodes a finished predecessor already fired an edge into.</summary>
    public required IReadOnlyList<string> ActivatedNodes { get; init; }

    public required IReadOnlyDictionary<string, int> RetryAttempts { get; init; }

    /// <summary>Nodes cleared to start but not settled; these run (again) on resume.</summary>
    public required IReadOnlyList<string> StartedNodes { get; init; }

    /// <summary>
    /// The nodes that wait for a signal, with their deadlines (<c>null</c>: none). They are not in
    /// <see cref="StartedNodes"/>: a wait isn't started again, it goes on.
    /// </summary>
    public IReadOnlyDictionary<string, DateTimeOffset?> Waits { get; init; } = new Dictionary<string, DateTimeOffset?>();

    /// <summary>Why this checkpoint can't be resumed (for example a loop in flight), or <c>null</c>.</summary>
    public string? NotResumableReason { get; init; }

    /// <summary>
    /// How many times in a row this run was resumed without completing a node since: 0 for a run that wasn't
    /// resumed or has made progress. Recovery stops resuming a run at <c>RecoveryPlanner.MaxResumesWithoutProgress</c>,
    /// so a run that kills its process can't take down node after node.
    /// </summary>
    public int ResumesWithoutProgress { get; init; }
}
