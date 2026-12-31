// <copyright file="IExecutionCheckpointSink.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Services;

using Workflow.Engine.Models;

/// <summary>Where a resumable execution saves its checkpoints.</summary>
public interface IExecutionCheckpointSink
{
    /// <summary>Saves a checkpoint durably.</summary>
    /// <param name="checkpoint">The checkpoint.</param>
    /// <param name="cancellationToken">Cancels the save.</param>
    /// <returns><c>false</c> when this node no longer owns the execution and must stop running it.</returns>
    Task<bool> SaveAsync(ExecutionCheckpoint checkpoint, CancellationToken cancellationToken = default);
}
