// <copyright file="LocalWaitServices.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

using Workflow.Engine.Models;
using Workflow.Engine.Services;
using Workflow.Persistence.Abstractions;

/// <summary>
/// What the supervisor needs to let runs wait on a server without a cluster. The host registers it only then, and only if
/// its stores keep waits.
/// </summary>
public sealed class LocalWaitServices
{
    /// <summary>How the owner of a run on such a server starts. It isn't an address, so no cluster takes it for a member.</summary>
    public const string OwnerPrefix = "single:";

    /// <summary>Gets the store of waits.</summary>
    public required IRunWaitStore Waits { get; init; }

    /// <summary>Gets the ownership store.</summary>
    public required IExecutionOwnershipStore Ownership { get; init; }

    /// <summary>Gets the history.</summary>
    public required IExecutionHistoryRepository History { get; init; }

    /// <summary>Gets the encryption of checkpoints and answers.</summary>
    public required IExecutionCheckpointProtector Protector { get; init; }

    /// <summary>Gets the checkpoint serializer.</summary>
    public ExecutionCheckpointCodec Codec { get; init; } = ExecutionCheckpointCodec.Default;

    /// <summary>Gets the timings; only the scan for waits that are over and the pauses between attempts matter here.</summary>
    public ExecutionPlacementOptions Options { get; init; } = new();

    /// <summary>Gets the owner of this process's runs. New for every process, so a run of an earlier one can be told apart.</summary>
    public string Owner { get; } = OwnerPrefix + Guid.NewGuid().ToString("N");
}

/// <summary>
/// The waits of a run on a server without a cluster. The run gets an ownership row when it first waits, and not before: a
/// run without a wait has none.
/// </summary>
public sealed class LocalRunWaits : IRunWaits
{
    private readonly LocalWaitServices services;
    private readonly Guid executionId;
    private readonly Guid workflowId;
    private readonly RunWaits inner;
    private volatile bool hasRow;

    /// <summary>Initializes a new instance of the <see cref="LocalRunWaits"/> class.</summary>
    /// <param name="services">The stores.</param>
    /// <param name="executionId">The execution.</param>
    /// <param name="workflowId">Its workflow.</param>
    /// <param name="hasRow">Whether it has its row already, because it was parked before.</param>
    public LocalRunWaits(LocalWaitServices services, Guid executionId, Guid workflowId, bool hasRow)
    {
        this.services = services;
        this.executionId = executionId;
        this.workflowId = workflowId;
        this.hasRow = hasRow;
        this.inner = new RunWaits(services.Waits, executionId, services.Owner, services.Protector, services.Codec);
    }

    /// <summary>Gets a value indicating whether there is a row to remove when the run is over.</summary>
    public bool HasRow => this.hasRow;

    /// <inheritdoc/>
    public async Task<WaitOutcome?> SettleAsync(string nodeId, bool timeOut, WaitStart? start = null, CancellationToken cancellationToken = default)
    {
        // The executor asks before it parks, so the row is always there by then.
        if (!this.hasRow)
        {
            await this.services.Ownership.TryCreateAsync(this.executionId, this.workflowId, this.services.Owner, resumable: false, cancellationToken).ConfigureAwait(false);
            this.hasRow = true;
        }

        return await this.inner.SettleAsync(nodeId, timeOut, start, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task<ParkResult> ParkAsync(ExecutionCheckpoint checkpoint, CancellationToken cancellationToken = default)
        => this.inner.ParkAsync(checkpoint, cancellationToken);
}
