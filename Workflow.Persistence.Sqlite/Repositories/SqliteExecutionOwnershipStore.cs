// <copyright file="SqliteExecutionOwnershipStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Repositories;

using LinqToDB;
using LinqToDB.Async;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Sqlite.Data;
using Workflow.Persistence.Sqlite.Data.Entities;

/// <summary>
/// SQLite <see cref="IExecutionOwnershipStore"/>. Every conditional method is one SQL statement
/// whose affected-row count is the result; <c>updated_at</c> comes from the database clock.
/// </summary>
public sealed class SqliteExecutionOwnershipStore : IExecutionOwnershipStore
{
    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="SqliteExecutionOwnershipStore"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    public SqliteExecutionOwnershipStore(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public async Task<bool> TryCreateAsync(Guid executionId, Guid workflowId, string owner, bool resumable, CancellationToken ct = default)
    {
        var id = executionId.ToString();
        var workflow = workflowId.ToString();
        var can = resumable ? 1 : 0;
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);

        // Without an update it is INSERT ... ON CONFLICT DO NOTHING. The columns left out get their defaults.
        return await db.ExecutionOwners
            .InsertOrUpdateAsync(
                () => new ExecutionOwnerEntity { ExecutionId = id, WorkflowId = workflow, Owner = owner, Resumable = can },
                null,
                ct)
            .ConfigureAwait(false) == 1;
    }

    /// <inheritdoc/>
    public async Task<bool> TrySaveCheckpointAsync(Guid executionId, string owner, long sequence, byte[] checkpoint, CancellationToken ct = default)
    {
        var id = executionId.ToString();
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        return await db.ExecutionOwners
            .Where(o => o.ExecutionId == id && o.Owner == owner && o.Sequence < sequence)
            .Set(o => o.Checkpoint, checkpoint)
            .Set(o => o.Sequence, sequence)
            .Set(o => o.UpdatedAt, () => SqliteFunctions.UtcText())
            .UpdateAsync(token: ct)
            .ConfigureAwait(false) == 1;
    }

    /// <inheritdoc/>
    public async Task<bool> TryClaimAsync(Guid executionId, string expectedOwner, string newOwner, CancellationToken ct = default)
    {
        var id = executionId.ToString();
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        return await db.ExecutionOwners
            .Where(o => o.ExecutionId == id && o.Owner == expectedOwner)
            .Set(o => o.Owner, newOwner)
            .Set(o => o.UpdatedAt, () => SqliteFunctions.UtcText())
            .UpdateAsync(token: ct)
            .ConfigureAwait(false) == 1;
    }

    /// <inheritdoc/>
    public async Task<bool> TryRemoveAsync(Guid executionId, string owner, CancellationToken ct = default)
    {
        var id = executionId.ToString();
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        return await db.ExecutionOwners
            .Where(o => o.ExecutionId == id && o.Owner == owner)
            .DeleteAsync(token: ct)
            .ConfigureAwait(false) == 1;
    }

    /// <inheritdoc/>
    public async Task<ExecutionOwnership?> GetAsync(Guid executionId, CancellationToken ct = default)
    {
        var id = executionId.ToString();
        await using var db = _factory.Create();
        var row = await db.ExecutionOwners.FirstOrDefaultAsync(o => o.ExecutionId == id, token: ct).ConfigureAwait(false);
        return row is null
            ? null
            : new ExecutionOwnership(executionId, Guid.Parse(row.WorkflowId), row.Owner, row.Resumable != 0, row.Sequence, row.Checkpoint, row.JustTaken != 0);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ExecutionOwnership>> ListAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();

        // Without the checkpoints, which can be megabytes each.
        var rows = await db.ExecutionOwners
            .Where(o => o.Owner != IRunWaitStore.ParkedOwner)
            .Select(o => new { o.ExecutionId, o.WorkflowId, o.Owner, o.Resumable, o.Sequence, o.JustTaken })
            .ToListAsync(token: ct)
            .ConfigureAwait(false);
        return rows
            .Select(row => new ExecutionOwnership(Guid.Parse(row.ExecutionId), Guid.Parse(row.WorkflowId), row.Owner, row.Resumable != 0, row.Sequence, null, row.JustTaken != 0))
            .ToList();
    }
}
