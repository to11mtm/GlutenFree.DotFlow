// <copyright file="WorkflowRevisionConflictException.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Abstractions;

/// <summary>A workflow was saved from a revision that is no longer the current one. Nothing was changed.</summary>
public sealed class WorkflowRevisionConflictException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="WorkflowRevisionConflictException"/> class.</summary>
    /// <param name="workflowId">The workflow.</param>
    /// <param name="expected">The revision the change was based on.</param>
    /// <param name="current">The revision that is current.</param>
    public WorkflowRevisionConflictException(Guid workflowId, int expected, int current)
        : base($"Workflow '{workflowId}' was changed by someone else: this save is based on revision {expected}, but revision {current} is current.")
    {
        this.Expected = expected;
        this.Current = current;
    }

    /// <summary>Gets the revision the change was based on.</summary>
    public int Expected { get; }

    /// <summary>Gets the current revision.</summary>
    public int Current { get; }
}
