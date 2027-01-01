// <copyright file="SqlServerWorkflowRepository.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

using LinqToDB.Async;

namespace Workflow.Persistence.SqlServer.Repositories;

using System.Text.Json;
using LinqToDB;
using LinqToDB.DataProvider.SqlServer;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.SqlServer.Data;
using Workflow.Persistence.SqlServer.Data.Entities;
using Workflow.Persistence.SqlServer.Serialization;

/// <summary>
/// 📋 SQL Server-backed implementation of <see cref="IWorkflowRepository"/>~ ✨💖
/// </summary>
/// <remarks>
/// Definitions are JSON as text, exactly as written. Tags are a JSON array, see <see cref="SqlServerFunctions.ContainsAll"/>.
/// </remarks>
public sealed class SqlServerWorkflowRepository : IWorkflowRepository
{
    private static readonly JsonSerializerOptions JsonOptions = WorkflowJsonOptions.Create();

    private readonly WorkflowDataConnectionFactory _factory;
    private readonly SharedReads<Guid, WorkflowEntity, WorkflowDefinition?> _reads;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqlServerWorkflowRepository"/> class~ 🔌.
    /// </summary>
    /// <param name="factory">The data connection factory.</param>
    public SqlServerWorkflowRepository(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _reads = new SharedReads<Guid, WorkflowEntity, WorkflowDefinition?>(ReadActiveAsync, entity => entity is null ? null : DeserializeEntity(entity));
    }

    /// <inheritdoc/>
    public bool SupportsRevisions => true;

    /// <inheritdoc/>
    public async Task<Guid> CreateAsync(WorkflowDefinition definition, ChangeContext? change, CancellationToken ct = default)
    {
        var id = definition.Id == Guid.Empty ? Guid.NewGuid() : definition.Id;
        var now = DateTimeOffset.UtcNow;

        var entity = new WorkflowEntity
        {
            Id = id,
            Name = definition.Name,
            Description = definition.Description,
            Definition = SerializeDefinition(definition with { Id = id }),
            Version = definition.Version.ToString(),
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
            Revision = 1,
            MessageSource = MessageTrigger.SourceOf(definition),
            Tags = definition.Tags.HasValue && definition.Tags.Value.Count > 0
                ? JsonSerializer.Serialize(definition.Tags.Value.ToArray())
                : null,
        };

        return await _factory.RunAsync(
            async db =>
            {
                await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
                await db.InsertAsync(entity, token: ct).ConfigureAwait(false);
                await db.InsertAsync(RevisionOf(entity, change?.Actor), token: ct).ConfigureAwait(false);
                await db.InsertAsync(AuditEntity.From(change, AuditActions.WorkflowCreate, entity), token: ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return id;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<WorkflowDefinition> UpdateAsync(Guid id, WorkflowDefinition definition, ChangeContext? change, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var json = SerializeDefinition(definition with { Id = id });
        var messageSource = MessageTrigger.SourceOf(definition);
        var tags = definition.Tags.HasValue && definition.Tags.Value.Count > 0
            ? JsonSerializer.Serialize(definition.Tags.Value.ToArray())
            : null;

        return await _factory.RunAsync(
            async db =>
            {
                await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);

                // Conditional, so that of two saves based on the same revision only one goes through. It also locks the row,
                // so the revision read back below is this save's own.
                var query = db.Workflows.Where(w => w.Id == id && w.IsActive);
                if (definition.Revision is { } expected)
                {
                    query = query.Where(w => w.Revision == expected);
                }

                var updated = await query
                    .Set(w => w.Definition, json)
                    .Set(w => w.Name, definition.Name)
                    .Set(w => w.Description, definition.Description)
                    .Set(w => w.Version, definition.Version.ToString())
                    .Set(w => w.UpdatedAt, now)
                    .Set(w => w.Tags, tags)
                    .Set(w => w.MessageSource, messageSource)
                    .Set(w => w.Revision, w => w.Revision + 1)
                    .UpdateAsync(token: ct)
                    .ConfigureAwait(false);

                var entity = await db.Workflows
                    .FirstOrDefaultAsync(w => w.Id == id && w.IsActive, token: ct)
                    .ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"Workflow {id} not found or is soft-deleted~ 😿");
                if (updated == 0)
                {
                    throw new WorkflowRevisionConflictException(id, definition.Revision ?? 0, entity.Revision);
                }

                await db.InsertAsync(RevisionOf(entity, change?.Actor), token: ct).ConfigureAwait(false);
                await db.InsertAsync(AuditEntity.From(change, AuditActions.WorkflowSave, entity), token: ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return DeserializeEntity(entity);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<WorkflowDefinition?> GetRevisionAsync(Guid id, int revision, CancellationToken ct = default)
    {
        return await _factory.RunAsync(
            async db =>
            {
                var row = await db.WorkflowRevisions
                    .FirstOrDefaultAsync(r => r.WorkflowId == id && r.Revision == revision, token: ct)
                    .ConfigureAwait(false);
                if (row is null)
                {
                    return null;
                }

                var createdAt = await db.Workflows
                    .Where(w => w.Id == id)
                    .Select(w => (DateTimeOffset?)w.CreatedAt)
                    .FirstOrDefaultAsync(token: ct)
                    .ConfigureAwait(false);
                var definition = JsonSerializer.Deserialize<WorkflowDefinition>(row.Definition, JsonOptions)
                    ?? throw new InvalidOperationException($"Failed to deserialise revision {revision} of workflow {id}.");
                return definition with
                {
                    CreatedAt = createdAt,
                    UpdatedAt = row.SavedAt,
                    Revision = row.Revision,
                };
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<PagedResult<WorkflowRevisionInfo>> ListRevisionsAsync(Guid id, Pagination pagination, CancellationToken ct = default)
    {
        return await _factory.RunAsync(
            async db =>
            {
                var query = db.WorkflowRevisions.Where(r => r.WorkflowId == id);
                var total = await query.CountAsync(token: ct).ConfigureAwait(false);
                var rows = await query
                    .OrderByDescending(r => r.Revision)
                    .Skip(pagination.Skip)
                    .Take(pagination.PageSize)
                    .Select(r => new { r.Revision, r.VersionLabel, r.SavedAt, r.SavedBy })
                    .ToListAsync(token: ct)
                    .ConfigureAwait(false);

                return new PagedResult<WorkflowRevisionInfo>(
                    rows.Select(r => new WorkflowRevisionInfo(r.Revision, r.VersionLabel, r.SavedAt, r.SavedBy)).ToList(),
                    total,
                    pagination.Page,
                    pagination.PageSize);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task<bool> DeleteAsync(Guid id, ChangeContext? change, CancellationToken ct = default)
        => SetActiveAsync(id, active: false, change, AuditActions.WorkflowDelete, ct);

    /// <inheritdoc/>
    public async Task<bool> PurgeAsync(Guid id, ChangeContext? change, CancellationToken ct = default)
    {
        return await _factory.RunAsync(
            async db =>
            {
                await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);

                var purged = await db.Workflows.FirstOrDefaultAsync(w => w.Id == id, token: ct).ConfigureAwait(false);

                // The runs are locked first, like everywhere that changes both a run and what belongs to it: whoever stores an answer
                // or ends a run waits here, and finds no run afterwards. In order, so that two purges can't block each other.
                await db.Executions
                    .AsSqlServer()
                    .WithRowLock()
                    .WithUpdLock()
                    .Where(e => e.WorkflowId == id)
                    .OrderBy(e => e.Id)
                    .Select(e => e.Id)
                    .ToListAsync(token: ct)
                    .ConfigureAwait(false);

                // One statement per table, however many runs there are.
                var runs = db.Executions.Where(e => e.WorkflowId == id).Select(e => e.Id);
                await db.ExecutionNodes.Where(n => runs.Contains(n.ExecutionId)).DeleteAsync(token: ct).ConfigureAwait(false);

                // One that is still waiting is kept: its receiver was promised to hear about the run.
                await db.CompletionNotices
                    .Where(n => runs.Contains(n.ExecutionId) && n.State != nameof(CompletionNoticeState.Waiting))
                    .DeleteAsync(token: ct)
                    .ConfigureAwait(false);
                await db.RunWaits.Where(w => runs.Contains(w.ExecutionId)).DeleteAsync(token: ct).ConfigureAwait(false);
                await db.ExecutionOwners.Where(o => runs.Contains(o.ExecutionId) && o.Owner == IRunWaitStore.ParkedOwner).DeleteAsync(token: ct).ConfigureAwait(false);
                await db.Variables
                    .Where(v => v.ScopeKind == nameof(VariableScopeKind.Execution) && runs.Contains(v.ScopeId!.Value))
                    .DeleteAsync(token: ct)
                    .ConfigureAwait(false);
                await db.Executions.Where(e => e.WorkflowId == id).DeleteAsync(token: ct).ConfigureAwait(false);
                await db.Variables.Where(v => v.ScopeKind == "Workflow" && v.ScopeId == id).DeleteAsync(token: ct).ConfigureAwait(false);

                var affected = await db.Workflows.Where(w => w.Id == id).DeleteAsync(token: ct).ConfigureAwait(false);
                // After the workflow row: a save that was in flight has finished by now, and a later one finds no workflow.
                await db.WorkflowRevisions.Where(r => r.WorkflowId == id).DeleteAsync(token: ct).ConfigureAwait(false);
                if (purged is not null && affected > 0)
                {
                    await db.InsertAsync(AuditEntity.From(change, AuditActions.WorkflowPurge, purged), token: ct).ConfigureAwait(false);
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
                return affected > 0;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task<bool> RestoreAsync(Guid id, ChangeContext? change, CancellationToken ct = default)
        => SetActiveAsync(id, active: true, change, AuditActions.WorkflowRestore, ct);

    /// <inheritdoc/>
    /// <remarks>Every start of a run reads its workflow, twice, so those of runs that start at the same time are read together.</remarks>
    public Task<WorkflowDefinition?> GetByIdAsync(Guid id, CancellationToken ct = default) => _reads.ReadAsync(id, ct);

    /// <inheritdoc/>
    public async Task<WorkflowDefinition?> GetByIdAsync(Guid id, bool includeDeleted, CancellationToken ct = default)
    {
        if (!includeDeleted)
        {
            return await GetByIdAsync(id, ct).ConfigureAwait(false);
        }

        var entity = await _factory.RunAsync(
            db => db.Workflows.FirstOrDefaultAsync(w => w.Id == id, token: ct),
            ct).ConfigureAwait(false);
        return entity is null ? null : DeserializeEntity(entity);
    }

    /// <inheritdoc/>
    public async Task<PagedResult<WorkflowDefinition>> GetAllAsync(
        WorkflowFilter filter,
        Pagination pagination,
        CancellationToken ct = default)
    {
        return await _factory.RunAsync(
            async db =>
            {
                var query = db.Workflows.AsQueryable();

                if (filter.IsActive.HasValue)
                {
                    query = query.Where(w => w.IsActive == filter.IsActive.Value);
                }

                if (filter.MessageSource is { } source)
                {
                    query = query.Where(w => w.MessageSource == source);
                }

                if (!string.IsNullOrWhiteSpace(filter.NameContains))
                {
                    var lower = filter.NameContains.ToLowerInvariant();
                    query = query.Where(w => w.Name.ToLower().Contains(lower));
                }

                if (filter.CreatedAfter.HasValue)
                {
                    var after = filter.CreatedAfter.Value;
                    query = query.Where(w => w.CreatedAt >= after);
                }

                if (filter.CreatedBefore.HasValue)
                {
                    var before = filter.CreatedBefore.Value;
                    query = query.Where(w => w.CreatedAt <= before);
                }

                // Before counting and paging, or a page would hold fewer workflows than there are.
                if (filter.Tags is { Length: > 0 } tags)
                {
                    var wanted = JsonSerializer.Serialize(tags);
                    query = query.Where(w => SqlServerFunctions.ContainsAll(w.Tags, wanted));
                }

                var totalCount = await query.CountAsync(token: ct).ConfigureAwait(false);
                var items = await query
                    .OrderBy(w => w.CreatedAt)
                    .ThenBy(w => w.Id)
                    .Skip(pagination.Skip)
                    .Take(pagination.PageSize)
                    .ToListAsync(token: ct)
                    .ConfigureAwait(false);

                return new PagedResult<WorkflowDefinition>(items.Select(DeserializeEntity).ToList(), totalCount, pagination.Page, pagination.PageSize);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<WorkflowDefinition>> SearchAsync(string query, CancellationToken ct = default)
    {
        return await _factory.RunAsync(
            async db =>
            {
                var lower = query.ToLowerInvariant();
                var items = await db.Workflows
                    .Where(w => w.IsActive &&
                        (w.Name.ToLower().Contains(lower) ||
                         (w.Description != null && w.Description.ToLower().Contains(lower))))
                    .ToListAsync(token: ct)
                    .ConfigureAwait(false);

                return items.Select(DeserializeEntity).ToList();
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> ExistsAsync(Guid id, CancellationToken ct = default)
    {
        return await _factory.RunAsync(
            db => db.Workflows
                .AnyAsync(w => w.Id == id && w.IsActive, token: ct),
            ct).ConfigureAwait(false);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private Task<IReadOnlyDictionary<Guid, WorkflowEntity>> ReadActiveAsync(IReadOnlyList<Guid> ids, bool wait)
    {
        var wanted = JsonSerializer.Serialize(ids);
        return _factory.RunAsync<IReadOnlyDictionary<Guid, WorkflowEntity>>(
            async db =>
            {
                // Looked up by the key: a scan of a small table would meet the locks of all others.
                var workflows = db.Workflows.AsSqlServer().WithForceSeek();
                workflows = wait ? workflows : workflows.WithNoWait();
                return await workflows
                    .Where(w => SqlServerFunctions.IsOneOf(w.Id, wanted) && w.IsActive)
                    .ToDictionaryAsync(w => w.Id)
                    .ConfigureAwait(false);
            },
            CancellationToken.None);
    }

    private async Task<bool> SetActiveAsync(Guid id, bool active, ChangeContext? change, string action, CancellationToken ct)
    {
        return await _factory.RunAsync(
            async db =>
            {
                await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
                var affected = await db.Workflows
                    .Where(w => w.Id == id && w.IsActive == !active)
                    .Set(w => w.IsActive, active)
                    .Set(w => w.UpdatedAt, DateTimeOffset.UtcNow)
                    .UpdateAsync(token: ct)
                    .ConfigureAwait(false);
                if (affected == 0)
                {
                    return false;
                }

                var entity = await db.Workflows.FirstAsync(w => w.Id == id, token: ct).ConfigureAwait(false);
                await db.InsertAsync(AuditEntity.From(change, action, entity), token: ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return true;
            },
            ct).ConfigureAwait(false);
    }

    private static string SerializeDefinition(WorkflowDefinition definition)
        => JsonSerializer.Serialize(definition with { Revision = null }, JsonOptions); // the column says which revision it is

    private static WorkflowRevisionEntity RevisionOf(WorkflowEntity entity, string? savedBy) => new()
    {
        WorkflowId = entity.Id,
        Revision = entity.Revision,
        Definition = entity.Definition,
        VersionLabel = entity.Version,
        SavedAt = entity.UpdatedAt,
        SavedBy = savedBy,
    };

    private static WorkflowDefinition DeserializeEntity(WorkflowEntity entity)
    {
        var definition = JsonSerializer.Deserialize<WorkflowDefinition>(entity.Definition, JsonOptions)
            ?? throw new InvalidOperationException($"Failed to deserialise definition for workflow {entity.Id}~ 😿");

        return definition with { CreatedAt = entity.CreatedAt, UpdatedAt = entity.UpdatedAt, Revision = entity.Revision };
    }
}
