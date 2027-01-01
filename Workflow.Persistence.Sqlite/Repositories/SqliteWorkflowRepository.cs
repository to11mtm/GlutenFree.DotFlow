// <copyright file="SqliteWorkflowRepository.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

using LinqToDB.Async;

namespace Workflow.Persistence.Sqlite.Repositories;

using System.Text.Json;
using LinqToDB;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Sqlite.Data;
using Workflow.Persistence.Sqlite.Data.Entities;
using Workflow.Persistence.Sqlite.Serialization;

/// <summary>
/// 📋 SQLite-backed implementation of <see cref="IWorkflowRepository"/>~ ✨💖
/// </summary>
/// <remarks>
/// CopilotNote: Uses linq2db for queries. Soft-delete is <c>is_active = 0</c>.
/// JSON serialization of WorkflowDefinition uses System.Text.Json with LanguageExt converters~ UwU 🪶
/// </remarks>
public sealed class SqliteWorkflowRepository : IWorkflowRepository
{
    private static readonly JsonSerializerOptions JsonOptions = LanguageExtJsonConverters.CreateOptions();

    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqliteWorkflowRepository"/> class~ 🔌.
    /// </summary>
    /// <param name="factory">The data connection factory.</param>
    public SqliteWorkflowRepository(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public bool SupportsRevisions => true;

    /// <inheritdoc/>
    public async Task<Guid> CreateAsync(WorkflowDefinition definition, ChangeContext? change, CancellationToken ct = default)
    {
        var id = definition.Id == Guid.Empty ? Guid.NewGuid() : definition.Id;
        var now = DateTimeOffset.UtcNow.ToString("O");

        var entity = new WorkflowEntity
        {
            Id = id.ToString(),
            Name = definition.Name,
            Description = definition.Description,
            Definition = SerializeDefinition(definition with { Id = id }),
            Version = definition.Version.ToString(),
            IsActive = 1,
            CreatedAt = now,
            UpdatedAt = now,
            Revision = 1,
            MessageSource = MessageTrigger.SourceOf(definition),
            Tags = definition.Tags.HasValue && definition.Tags.Value.Count > 0
                ? string.Join(",", definition.Tags.Value)
                : null,
            Metadata = null,
        };

        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        await db.InsertAsync(entity, token: ct).ConfigureAwait(false);
        await db.InsertAsync(RevisionOf(entity, change?.Actor), token: ct).ConfigureAwait(false);
        await db.InsertAsync(AuditEntity.From(change, AuditActions.WorkflowCreate, entity), token: ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return id;
    }

    /// <inheritdoc/>
    public async Task<WorkflowDefinition> UpdateAsync(Guid id, WorkflowDefinition definition, ChangeContext? change, CancellationToken ct = default)
    {
        var key = id.ToString();
        var now = DateTimeOffset.UtcNow.ToString("O");
        var json = SerializeDefinition(definition with { Id = id });
        var messageSource = MessageTrigger.SourceOf(definition);
        var tags = definition.Tags.HasValue && definition.Tags.Value.Count > 0
            ? string.Join(",", definition.Tags.Value)
            : null;

        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);

        // Conditional, so that of two saves based on the same revision only one goes through. It also locks the row,
        // so the revision read back below is this save's own.
        var query = db.Workflows.Where(w => w.Id == key && w.IsActive == 1);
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
            .FirstOrDefaultAsync(w => w.Id == key && w.IsActive == 1, token: ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Workflow {id} not found or is soft-deleted~ 😿");
        if (updated == 0)
        {
            throw new WorkflowRevisionConflictException(id, definition.Revision ?? 0, entity.Revision);
        }

        await db.InsertAsync(RevisionOf(entity, change?.Actor), token: ct).ConfigureAwait(false);
        await db.InsertAsync(AuditEntity.From(change, AuditActions.WorkflowSave, entity), token: ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return DeserializeDefinition(entity);
    }

    /// <inheritdoc/>
    public async Task<WorkflowDefinition?> GetRevisionAsync(Guid id, int revision, CancellationToken ct = default)
    {
        var key = id.ToString();
        await using var db = _factory.Create();
        var row = await db.WorkflowRevisions
            .FirstOrDefaultAsync(r => r.WorkflowId == key && r.Revision == revision, token: ct)
            .ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        var createdAt = await db.Workflows
            .Where(w => w.Id == key)
            .Select(w => w.CreatedAt)
            .FirstOrDefaultAsync(token: ct)
            .ConfigureAwait(false);
        var definition = JsonSerializer.Deserialize<WorkflowDefinition>(row.Definition, JsonOptions)
            ?? throw new InvalidOperationException($"Failed to deserialise revision {revision} of workflow {id}.");
        return definition with
        {
            CreatedAt = createdAt is null ? null : ParseTimestamp(createdAt),
            UpdatedAt = ParseTimestamp(row.SavedAt),
            Revision = row.Revision,
        };
    }

    /// <inheritdoc/>
    public async Task<PagedResult<WorkflowRevisionInfo>> ListRevisionsAsync(Guid id, Pagination pagination, CancellationToken ct = default)
    {
        var key = id.ToString();
        await using var db = _factory.Create();
        var query = db.WorkflowRevisions.Where(r => r.WorkflowId == key);
        var total = await query.CountAsync(token: ct).ConfigureAwait(false);
        var rows = await query
            .OrderByDescending(r => r.Revision)
            .Skip(pagination.Skip)
            .Take(pagination.PageSize)
            .Select(r => new { r.Revision, r.VersionLabel, r.SavedAt, r.SavedBy })
            .ToListAsync(token: ct)
            .ConfigureAwait(false);

        return new PagedResult<WorkflowRevisionInfo>(
            rows.Select(r => new WorkflowRevisionInfo(r.Revision, r.VersionLabel, ParseTimestamp(r.SavedAt), r.SavedBy)).ToList(),
            total,
            pagination.Page,
            pagination.PageSize);
    }

    /// <inheritdoc/>
    public Task<bool> DeleteAsync(Guid id, ChangeContext? change, CancellationToken ct = default)
        => SetActiveAsync(id, active: false, change, AuditActions.WorkflowDelete, ct);

    /// <inheritdoc/>
    public async Task<bool> PurgeAsync(Guid id, ChangeContext? change, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        var idStr = id.ToString();

        var purged = await db.Workflows.FirstOrDefaultAsync(w => w.Id == idStr, token: ct).ConfigureAwait(false);

        // One statement per table, however many runs there are. The transaction has the write lock, so nothing is added meanwhile.
        var runs = db.Executions.Where(e => e.WorkflowId == idStr).Select(e => e.Id);
        await db.ExecutionNodes.Where(n => runs.Contains(n.ExecutionId)).DeleteAsync(token: ct).ConfigureAwait(false);

        // One that is still waiting is kept: its receiver was promised to hear about the run.
        await db.CompletionNotices
            .Where(n => runs.Contains(n.ExecutionId) && n.State != nameof(CompletionNoticeState.Waiting))
            .DeleteAsync(token: ct)
            .ConfigureAwait(false);
        await db.RunWaits.Where(w => runs.Contains(w.ExecutionId)).DeleteAsync(token: ct).ConfigureAwait(false);
        await db.ExecutionOwners.Where(o => runs.Contains(o.ExecutionId) && o.Owner == IRunWaitStore.ParkedOwner).DeleteAsync(token: ct).ConfigureAwait(false);
        await db.Variables
            .Where(v => v.ScopeKind == nameof(VariableScopeKind.Execution) && runs.Contains(v.ScopeId!))
            .DeleteAsync(token: ct)
            .ConfigureAwait(false);
        await db.Executions.Where(e => e.WorkflowId == idStr).DeleteAsync(token: ct).ConfigureAwait(false);
        await db.Variables.Where(v => v.ScopeKind == nameof(VariableScopeKind.Workflow) && v.ScopeId == idStr).DeleteAsync(token: ct).ConfigureAwait(false);

        var affected = await db.Workflows
            .Where(w => w.Id == idStr)
            .DeleteAsync(token: ct)
            .ConfigureAwait(false);

        // After the workflow row: a save that was in flight has finished by now, and a later one finds no workflow.
        await db.WorkflowRevisions.Where(r => r.WorkflowId == idStr).DeleteAsync(token: ct).ConfigureAwait(false);
        if (purged is not null && affected > 0)
        {
            await db.InsertAsync(AuditEntity.From(change, AuditActions.WorkflowPurge, purged), token: ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return affected > 0;
    }

    /// <inheritdoc/>
    public Task<bool> RestoreAsync(Guid id, ChangeContext? change, CancellationToken ct = default)
        => SetActiveAsync(id, active: true, change, AuditActions.WorkflowRestore, ct);

    /// <inheritdoc/>
    public async Task<WorkflowDefinition?> GetByIdAsync(Guid id, CancellationToken ct = default)
        => await GetByIdAsync(id, includeDeleted: false, ct).ConfigureAwait(false);

    /// <inheritdoc/>
    public async Task<WorkflowDefinition?> GetByIdAsync(Guid id, bool includeDeleted, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var query = db.Workflows.Where(w => w.Id == id.ToString());
        if (!includeDeleted)
        {
            query = query.Where(w => w.IsActive == 1);
        }

        var entity = await query.FirstOrDefaultAsync(token: ct).ConfigureAwait(false);
        return entity is null ? null : DeserializeDefinition(entity);
    }

    /// <inheritdoc/>
    public async Task<PagedResult<WorkflowDefinition>> GetAllAsync(
        WorkflowFilter filter,
        Pagination pagination,
        CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var query = db.Workflows.AsQueryable();

        if (filter.IsActive.HasValue)
        {
            query = query.Where(w => w.IsActive == (filter.IsActive.Value ? 1 : 0));
        }

        if (filter.MessageSource is { } source)
        {
            query = query.Where(w => w.MessageSource == source);
        }

        if (!string.IsNullOrWhiteSpace(filter.NameContains))
        {
            var nameLower = filter.NameContains.ToLowerInvariant();
            query = query.Where(w => w.Name.ToLower().Contains(nameLower));
        }

        if (filter.Tags is { Length: > 0 })
        {
            // The tags are stored joined with commas, so one with a comma in it counts as several here.
            foreach (var tag in filter.Tags)
            {
                var t = tag;
                query = query.Where(w => SqliteFunctions.HasTag(w.Tags, t));
            }
        }

        if (filter.CreatedAfter.HasValue)
        {
            var after = filter.CreatedAfter.Value.ToString("O");
            query = query.Where(w => string.Compare(w.CreatedAt, after, StringComparison.Ordinal) >= 0);
        }

        if (filter.CreatedBefore.HasValue)
        {
            var before = filter.CreatedBefore.Value.ToString("O");
            query = query.Where(w => string.Compare(w.CreatedAt, before, StringComparison.Ordinal) <= 0);
        }

        var totalCount = await query.CountAsync(token: ct).ConfigureAwait(false);
        var items = await query
            .OrderBy(w => w.CreatedAt)
            .Skip(pagination.Skip)
            .Take(pagination.PageSize)
            .ToListAsync(token: ct)
            .ConfigureAwait(false);

        return new PagedResult<WorkflowDefinition>(
            items.Select(DeserializeDefinition).ToList(),
            totalCount,
            pagination.Page,
            pagination.PageSize);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<WorkflowDefinition>> SearchAsync(string query, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var lower = query.ToLowerInvariant();
        var items = await db.Workflows
            .Where(w => w.IsActive == 1 &&
                (w.Name.ToLower().Contains(lower) ||
                 (w.Description != null && w.Description.ToLower().Contains(lower))))
            .ToListAsync(token: ct)
            .ConfigureAwait(false);

        return items.Select(DeserializeDefinition).ToList();
    }

    /// <inheritdoc/>
    public async Task<bool> ExistsAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.Workflows
            .AnyAsync(w => w.Id == id.ToString() && w.IsActive == 1, token: ct)
            .ConfigureAwait(false);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private async Task<bool> SetActiveAsync(Guid id, bool active, ChangeContext? change, string action, CancellationToken ct)
    {
        var key = id.ToString();
        var (from, to) = active ? (0, 1) : (1, 0);
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        var affected = await db.Workflows
            .Where(w => w.Id == key && w.IsActive == from)
            .Set(w => w.IsActive, to)
            .Set(w => w.UpdatedAt, DateTimeOffset.UtcNow.ToString("O"))
            .UpdateAsync(token: ct)
            .ConfigureAwait(false);
        if (affected == 0)
        {
            return false;
        }

        var entity = await db.Workflows.FirstAsync(w => w.Id == key, token: ct).ConfigureAwait(false);
        await db.InsertAsync(AuditEntity.From(change, action, entity), token: ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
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

    private static DateTimeOffset ParseTimestamp(string value)
        => DateTimeOffset.Parse(value, null, System.Globalization.DateTimeStyles.RoundtripKind);

    private static WorkflowDefinition DeserializeDefinition(WorkflowEntity entity)
    {
        var definition = JsonSerializer.Deserialize<WorkflowDefinition>(entity.Definition, JsonOptions)
            ?? throw new InvalidOperationException($"Failed to deserialise definition for workflow {entity.Id}~ 😿");

        // Patch in timestamps from the entity columns (source of truth)~ 💖
        var createdAt = ParseTimestamp(entity.CreatedAt);
        var updatedAt = ParseTimestamp(entity.UpdatedAt);

        return definition with { CreatedAt = createdAt, UpdatedAt = updatedAt, Revision = entity.Revision };
    }
}

