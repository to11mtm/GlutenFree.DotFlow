// <copyright file="EndExecutionResult.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Models;

/// <summary>What <c>IExecutionHistoryRepository.EndExecutionAsync</c> found.</summary>
public enum EndExecutionResult
{
    /// <summary>The run was unfinished and now has this end.</summary>
    Ended,

    /// <summary>The run had already ended (or wasn't in the required state): nothing was changed.</summary>
    Unchanged,

    /// <summary>There is no record of the run: nothing was written.</summary>
    Missing,
}
