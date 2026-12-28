// <copyright file="IExecutionOwnershipStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Abstractions;

/// <summary>
/// Which cluster node owns each unfinished execution, plus the latest checkpoint of resumable ones.
/// </summary>
/// <remarks>
/// Each method is atomic. The conditional ones return <c>false</c> when the caller is not (or no
/// longer) the owner: it must then stop working on the execution.
/// </remarks>
public interface IExecutionOwnershipStore
{
    /// <summary>Records a new execution. Returns <c>false</c> if a row already exists.</summary>
    Task<bool> TryCreateAsync(Guid executionId, Guid workflowId, string owner, bool resumable, CancellationToken ct = default);

    /// <summary>
    /// Replaces the checkpoint if <paramref name="owner"/> still owns the execution and
    /// <paramref name="sequence"/> is higher than the stored one.
    /// </summary>
    Task<bool> TrySaveCheckpointAsync(Guid executionId, string owner, long sequence, byte[] checkpoint, CancellationToken ct = default);

    /// <summary>Moves the execution from <paramref name="expectedOwner"/> to <paramref name="newOwner"/>.</summary>
    Task<bool> TryClaimAsync(Guid executionId, string expectedOwner, string newOwner, CancellationToken ct = default);

    /// <summary>Gets one row including its checkpoint, or <c>null</c>.</summary>
    Task<ExecutionOwnership?> GetAsync(Guid executionId, CancellationToken ct = default);

    /// <summary>
    /// Lists the rows, without checkpoints. Parked runs (<see cref="IRunWaitStore.ParkedOwner"/>) are left out: nobody has to
    /// look after them, and there can be thousands.
    /// </summary>
    Task<IReadOnlyList<ExecutionOwnership>> ListAsync(CancellationToken ct = default);

    /// <summary>Removes the row of a finished execution if <paramref name="owner"/> still owns it.</summary>
    Task<bool> TryRemoveAsync(Guid executionId, string owner, CancellationToken ct = default);
}

/// <summary>One unfinished execution and its owner.</summary>
/// <param name="ExecutionId">The execution.</param>
/// <param name="WorkflowId">The workflow it runs.</param>
/// <param name="Owner">The owning node, as <c>host:port#uid</c>.</param>
/// <param name="Resumable">Whether the workflow opted in to resume after a node failure.</param>
/// <param name="Sequence">Sequence of the stored checkpoint; 0 when there is none.</param>
/// <param name="Checkpoint">The encrypted checkpoint, when loaded and present.</param>
/// <param name="JustTaken">Whether the owner took it after a wait and hasn't learned yet how the wait ended. So it has begun nothing.</param>
public sealed record ExecutionOwnership(
    Guid ExecutionId,
    Guid WorkflowId,
    string Owner,
    bool Resumable,
    long Sequence,
    byte[]? Checkpoint,
    bool JustTaken = false);
