// <copyright file="ExecutionCheckpointSink.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

using Microsoft.Extensions.Logging;
using Workflow.Engine.Models;
using Workflow.Engine.Serialization;
using Workflow.Engine.Services;
using Workflow.Persistence.Abstractions;

/// <summary>Encrypts and decrypts checkpoint bytes before they reach the store. Implemented by the host (Data Protection).</summary>
public interface IExecutionCheckpointProtector
{
    /// <summary>Encrypts <paramref name="plain"/>.</summary>
    /// <param name="plain">The serialized checkpoint.</param>
    /// <returns>The ciphertext.</returns>
    byte[] Protect(byte[] plain);

    /// <summary>Decrypts <paramref name="protectedBytes"/>; throws when they can't be read.</summary>
    /// <param name="protectedBytes">The ciphertext.</param>
    /// <returns>The serialized checkpoint.</returns>
    byte[] Unprotect(byte[] protectedBytes);
}

/// <summary>
/// The checkpoint (de)serializer. <see cref="Serialize"/> throws <see cref="WireSerializationException"/>
/// for values it can't store; <see cref="Deserialize"/> throws for bytes it can't read.
/// </summary>
/// <param name="Serialize">Checkpoint to bytes.</param>
/// <param name="Deserialize">Bytes to checkpoint.</param>
public sealed record ExecutionCheckpointCodec(
    Func<ExecutionCheckpoint, byte[]> Serialize,
    Func<byte[], ExecutionCheckpoint> Deserialize)
{
    /// <summary>
    /// Gets a codec that stores nothing: every checkpoint is saved as "not resumable" and none is ever read.
    /// Used until a real serializer is registered; a resumable run then still runs, and fails with a clear reason on node failure.
    /// </summary>
    public static ExecutionCheckpointCodec Unavailable { get; } = new(
        _ => throw new WireSerializationException("No checkpoint serializer is registered."),
        _ => throw new InvalidOperationException("No checkpoint serializer is registered."));
}

/// <summary>
/// Phase 4.4 — saves the checkpoints of a resumable execution to the ownership store, encrypted.
/// </summary>
/// <remarks>
/// <see cref="SaveAsync"/> returns <c>false</c> only when this node really no longer owns the run.
/// A save that matched no row is checked against the row: when we still own it and it holds this very
/// sequence, an earlier attempt succeeded and only its reply was lost.
/// </remarks>
public sealed class ExecutionCheckpointSink : IExecutionCheckpointSink
{
    private readonly IExecutionOwnershipStore store;
    private readonly string owner;
    private readonly IExecutionCheckpointProtector protector;
    private readonly ExecutionCheckpointCodec codec;
    private readonly ILogger logger;
    private int warned;

    /// <summary>Initializes a new instance of the <see cref="ExecutionCheckpointSink"/> class.</summary>
    /// <param name="store">The ownership store.</param>
    /// <param name="owner">This node's owner string.</param>
    /// <param name="protector">Encrypts the bytes.</param>
    /// <param name="codec">Serializes the checkpoint.</param>
    /// <param name="logger">The logger.</param>
    public ExecutionCheckpointSink(
        IExecutionOwnershipStore store,
        string owner,
        IExecutionCheckpointProtector protector,
        ExecutionCheckpointCodec codec,
        ILogger logger)
    {
        this.store = store;
        this.owner = owner;
        this.protector = protector;
        this.codec = codec;
        this.logger = logger;
    }

    /// <inheritdoc/>
    public async Task<bool> SaveAsync(ExecutionCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        var bytes = this.Serialize(checkpoint);
        var encrypted = this.protector.Protect(bytes);

        if (await this.store.TrySaveCheckpointAsync(checkpoint.ExecutionId, this.owner, checkpoint.Sequence, encrypted, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        // Not saved: either ownership moved on, or an earlier attempt of this very save went through.
        var row = await this.store.GetAsync(checkpoint.ExecutionId, cancellationToken).ConfigureAwait(false);
        if (row is null || !string.Equals(row.Owner, this.owner, StringComparison.Ordinal))
        {
            return false;
        }

        if (row.Sequence >= checkpoint.Sequence)
        {
            return true;
        }

        // We own the row and it is older than this checkpoint, yet the write matched nothing. That is neither
        // a lost owner nor a lost reply; do not guess either way.
        throw new InvalidOperationException(
            $"Saving checkpoint {checkpoint.Sequence} of execution {checkpoint.ExecutionId} was refused although this node owns it (stored sequence {row.Sequence}).");
    }

    private byte[] Serialize(ExecutionCheckpoint checkpoint)
    {
        try
        {
            return this.codec.Serialize(checkpoint);
        }
        catch (WireSerializationException ex)
        {
            var reason = $"A value can't be stored in a checkpoint: {ex.Message}";
            if (Interlocked.Exchange(ref this.warned, 1) == 0)
            {
                this.logger.LogWarning(
                    ex,
                    "Execution {ExecutionId} can run but can't be resumed after a node failure: {Reason}",
                    checkpoint.ExecutionId,
                    reason);
            }

            // Keep the row's sequence moving and record why resuming is impossible; the run itself carries on.
            return this.codec.Serialize(checkpoint with
            {
                NodeOutputs = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
                Variables = new Dictionary<string, object?>(),
                Inputs = new Dictionary<string, object?>(),
                NotResumableReason = reason,
            });
        }
    }
}
