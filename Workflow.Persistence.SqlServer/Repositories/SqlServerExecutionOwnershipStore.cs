// <copyright file="SqlServerExecutionOwnershipStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Repositories;

using LinqToDB;
using LinqToDB.Async;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.SqlServer.Data;
using Workflow.Persistence.SqlServer.Data.Entities;

/// <summary>
/// SQL Server <see cref="IExecutionOwnershipStore"/>. Every conditional method is one SQL statement
/// whose affected-row count is the result; <c>updated_at</c> comes from the database clock.
/// </summary>
public sealed class SqlServerExecutionOwnershipStore : IExecutionOwnershipStore
{
    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="SqlServerExecutionOwnershipStore"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    public SqlServerExecutionOwnershipStore(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public async Task<bool> TryCreateAsync(Guid executionId, Guid workflowId, string owner, bool resumable, CancellationToken ct = default)
    {
        return await _factory.RunAsync(
            async db =>
            {
                // The columns left out get their defaults.
                return await db.ExecutionOwners
                    .Merge(MergeHint.OneAtATime)
                    .Using(db.SelectQuery(() => new { Id = executionId }))
                    .On(o => o.ExecutionId, wanted => wanted.Id)
                    .InsertWhenNotMatched(wanted => new ExecutionOwnerEntity { ExecutionId = wanted.Id, WorkflowId = workflowId, Owner = owner, Resumable = resumable })
                    .MergeAsync(ct)
                    .ConfigureAwait(false) == 1;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> TrySaveCheckpointAsync(Guid executionId, string owner, long sequence, byte[] checkpoint, CancellationToken ct = default)
    {
        return await _factory.RunAsync(
            async db =>
            {
                return await db.ExecutionOwners
                    .Where(o => o.ExecutionId == executionId && o.Owner == owner && o.Sequence < sequence)
                    .Set(o => o.Checkpoint, checkpoint)
                    .Set(o => o.Sequence, sequence)
                    .Set(o => o.UpdatedAt, () => SqlServerFunctions.Clock())
                    .UpdateAsync(token: ct)
                    .ConfigureAwait(false) == 1;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> TryClaimAsync(Guid executionId, string expectedOwner, string newOwner, CancellationToken ct = default)
    {
        return await _factory.RunAsync(
            async db =>
            {
                return await db.ExecutionOwners
                    .Where(o => o.ExecutionId == executionId && o.Owner == expectedOwner)
                    .Set(o => o.Owner, newOwner)
                    .Set(o => o.UpdatedAt, () => SqlServerFunctions.Clock())
                    .UpdateAsync(token: ct)
                    .ConfigureAwait(false) == 1;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> TryRemoveAsync(Guid executionId, string owner, CancellationToken ct = default)
    {
        return await _factory.RunAsync(
            async db =>
            {
                return await db.ExecutionOwners
                    .Where(o => o.ExecutionId == executionId && o.Owner == owner)
                    .DeleteAsync(token: ct)
                    .ConfigureAwait(false) == 1;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<ExecutionOwnership?> GetAsync(Guid executionId, CancellationToken ct = default)
    {
        return await _factory.RunAsync(
            async db =>
            {
                var row = await db.ExecutionOwners.FirstOrDefaultAsync(o => o.ExecutionId == executionId, token: ct).ConfigureAwait(false);
                return row is null
                    ? null
                    : new ExecutionOwnership(executionId, row.WorkflowId, row.Owner, row.Resumable, row.Sequence, row.Checkpoint, row.JustTaken);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ExecutionOwnership>> ListAsync(CancellationToken ct = default)
    {
        return await _factory.RunAsync(
            async db =>
            {
                // Without the checkpoints, which can be megabytes each.
                var rows = await db.ExecutionOwners
                    .Where(o => o.Owner != IRunWaitStore.ParkedOwner)
                    .Select(o => new { o.ExecutionId, o.WorkflowId, o.Owner, o.Resumable, o.Sequence, o.JustTaken })
                    .ToListAsync(token: ct)
                    .ConfigureAwait(false);
                return rows
                    .Select(row => new ExecutionOwnership(row.ExecutionId, row.WorkflowId, row.Owner, row.Resumable, row.Sequence, null, row.JustTaken))
                    .ToList();
            },
            ct).ConfigureAwait(false);
    }
}
