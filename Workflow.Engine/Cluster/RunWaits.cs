// <copyright file="RunWaits.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

using Workflow.Engine.Models;
using Workflow.Engine.Services;
using Workflow.Persistence.Abstractions;

/// <summary><see cref="IRunWaits"/> over the store, for one execution and its owner. Answers are encrypted there.</summary>
public sealed class RunWaits : IRunWaits
{
    private readonly IRunWaitStore store;
    private readonly Guid executionId;
    private readonly string owner;
    private readonly IExecutionCheckpointProtector protector;
    private readonly ExecutionCheckpointCodec codec;

    /// <summary>Initializes a new instance of the <see cref="RunWaits"/> class.</summary>
    /// <param name="store">The store.</param>
    /// <param name="executionId">The execution.</param>
    /// <param name="owner">This node's owner string.</param>
    /// <param name="protector">Decrypts answers and encrypts checkpoints.</param>
    /// <param name="codec">Serializes checkpoints.</param>
    public RunWaits(IRunWaitStore store, Guid executionId, string owner, IExecutionCheckpointProtector protector, ExecutionCheckpointCodec codec)
    {
        this.store = store;
        this.executionId = executionId;
        this.owner = owner;
        this.protector = protector;
        this.codec = codec;
    }

    /// <inheritdoc/>
    public Task<ParkResult> ParkAsync(ExecutionCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        var bytes = this.protector.Protect(this.codec.Serialize(checkpoint));
        return this.store.TryParkAsync(
            new ParkedRun(this.executionId, this.owner, checkpoint.Sequence, bytes, checkpoint.Waits, DateTimeOffset.UtcNow), cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<WaitOutcome?> SettleAsync(string nodeId, bool timeOut, WaitStart? start = null, CancellationToken cancellationToken = default)
    {
        var outcome = await this.store.SettleAsync(this.executionId, this.owner, nodeId, timeOut, DateTimeOffset.UtcNow, start, cancellationToken).ConfigureAwait(false);
        if (outcome?.Payload is not { } payload)
        {
            return outcome;
        }

        try
        {
            return outcome with { Payload = this.protector.Unprotect(payload) };
        }
        catch (Exception ex)
        {
            throw new UnreadableAnswerException(ex);
        }
    }
}
