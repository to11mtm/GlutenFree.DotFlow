// <copyright file="InMemoryExecutionOwnershipStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Abstractions;

/// <summary>
/// Thread-safe in-memory <see cref="IExecutionOwnershipStore"/> for tests and single-process use.
/// Loses state when the process ends.
/// </summary>
public sealed class InMemoryExecutionOwnershipStore : IExecutionOwnershipStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Row> _rows = new();

    /// <inheritdoc />
    public Task<bool> TryCreateAsync(Guid executionId, Guid workflowId, string owner, bool resumable, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (_gate)
        {
            if (_rows.ContainsKey(executionId))
            {
                return Task.FromResult(false);
            }

            _rows[executionId] = new Row(workflowId, owner, resumable, 0, null);
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc />
    public Task<bool> TrySaveCheckpointAsync(Guid executionId, string owner, long sequence, byte[] checkpoint, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        lock (_gate)
        {
            if (!_rows.TryGetValue(executionId, out var row) || row.Owner != owner || sequence <= row.Sequence)
            {
                return Task.FromResult(false);
            }

            _rows[executionId] = row with { Sequence = sequence, Checkpoint = (byte[])checkpoint.Clone() };
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc />
    public Task<bool> TryClaimAsync(Guid executionId, string expectedOwner, string newOwner, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(newOwner);
        lock (_gate)
        {
            if (!_rows.TryGetValue(executionId, out var row) || row.Owner != expectedOwner)
            {
                return Task.FromResult(false);
            }

            _rows[executionId] = row with { Owner = newOwner };
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc />
    public Task<ExecutionOwnership?> GetAsync(Guid executionId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_rows.TryGetValue(executionId, out var row) ? ToModel(executionId, row, includeCheckpoint: true) : null);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ExecutionOwnership>> ListAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            IReadOnlyList<ExecutionOwnership> all = _rows
                .Where(kv => kv.Value.Owner != IRunWaitStore.ParkedOwner)
                .Select(kv => ToModel(kv.Key, kv.Value, includeCheckpoint: false))
                .ToList();
            return Task.FromResult(all);
        }
    }

    /// <inheritdoc />
    public Task<bool> TryRemoveAsync(Guid executionId, string owner, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_rows.TryGetValue(executionId, out var row) || row.Owner != owner)
            {
                return Task.FromResult(false);
            }

            _rows.Remove(executionId);
            return Task.FromResult(true);
        }
    }

    private static ExecutionOwnership ToModel(Guid id, Row row, bool includeCheckpoint)
        => new(id, row.WorkflowId, row.Owner, row.Resumable, row.Sequence,
            includeCheckpoint && row.Checkpoint is not null ? (byte[])row.Checkpoint.Clone() : null);

    private sealed record Row(Guid WorkflowId, string Owner, bool Resumable, long Sequence, byte[]? Checkpoint);
}
