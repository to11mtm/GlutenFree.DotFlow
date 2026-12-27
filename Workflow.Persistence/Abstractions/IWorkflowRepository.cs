// <copyright file="IWorkflowRepository.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Abstractions;

using Workflow.Core.Models;
using Workflow.Persistence.Models;

/// <summary>
/// 📋 Repository for persisting and querying workflow definitions.
/// Supports soft delete by default with optional hard purge~ ✨💖
/// </summary>
/// <remarks>
/// CopilotNote: <see cref="DeleteAsync"/> is a soft delete (sets <c>is_active = false</c>).
/// Use <see cref="PurgeAsync"/> to hard-delete a workflow and all its related records.
/// Use <see cref="RestoreAsync"/> to un-delete a soft-deleted workflow~ UwU 🔄
/// </remarks>
public interface IWorkflowRepository
{
    /// <summary>
    /// Gets a value indicating whether every save is kept as a numbered revision. When false, definitions have no
    /// <see cref="WorkflowDefinition.Revision"/> and the revision methods throw <see cref="NotSupportedException"/>.
    /// </summary>
    bool SupportsRevisions => false;

    /// <summary>Creates a new workflow definition and returns its ID~ ✨.</summary>
    Task<Guid> CreateAsync(WorkflowDefinition definition, CancellationToken ct = default)
        => this.CreateAsync(definition, null, ct);

    /// <summary>Creates a new workflow definition as revision 1 and returns its ID.</summary>
    /// <param name="definition">The definition; its <see cref="WorkflowDefinition.Revision"/> is ignored.</param>
    /// <param name="change">Who saves it, for the revision list and the audit log.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<Guid> CreateAsync(WorkflowDefinition definition, ChangeContext? change, CancellationToken ct = default);

    /// <summary>Updates an existing workflow definition~ 📝.</summary>
    Task UpdateAsync(Guid id, WorkflowDefinition definition, CancellationToken ct = default)
        => this.UpdateAsync(id, definition, null, ct);

    /// <summary>
    /// Saves a new revision of a workflow and returns it as stored. If <see cref="WorkflowDefinition.Revision"/> is
    /// set, it must be the current revision.
    /// </summary>
    /// <param name="id">The workflow.</param>
    /// <param name="definition">The new definition.</param>
    /// <param name="change">Who saves it, for the revision list and the audit log.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="WorkflowRevisionConflictException">Another revision is current. Nothing was saved.</exception>
    Task<WorkflowDefinition> UpdateAsync(Guid id, WorkflowDefinition definition, ChangeContext? change, CancellationToken ct = default);

    /// <summary>Gets a workflow as it was saved at a revision, also when the workflow is soft-deleted. Null if there is none.</summary>
    Task<WorkflowDefinition?> GetRevisionAsync(Guid id, int revision, CancellationToken ct = default)
        => throw new NotSupportedException("This persistence provider keeps no workflow revisions.");

    /// <summary>Lists the revisions of a workflow, newest first, also when the workflow is soft-deleted.</summary>
    Task<PagedResult<WorkflowRevisionInfo>> ListRevisionsAsync(Guid id, Pagination pagination, CancellationToken ct = default)
        => throw new NotSupportedException("This persistence provider keeps no workflow revisions.");

    /// <summary>Soft-deletes a workflow (sets <c>is_active = false</c>). Returns <c>true</c> if found~ 🗑️.</summary>
    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
        => this.DeleteAsync(id, null, ct);

    /// <summary>Soft-deletes a workflow. Returns <c>true</c> if found.</summary>
    Task<bool> DeleteAsync(Guid id, ChangeContext? change, CancellationToken ct = default);

    /// <summary>
    /// Hard-deletes a workflow and all related records (revisions, executions, variables).
    /// Returns <c>true</c> if found and purged~ ⚠️.
    /// </summary>
    Task<bool> PurgeAsync(Guid id, CancellationToken ct = default)
        => this.PurgeAsync(id, null, ct);

    /// <summary>Hard-deletes a workflow and all related records. Its audit rows stay. Returns <c>true</c> if found.</summary>
    Task<bool> PurgeAsync(Guid id, ChangeContext? change, CancellationToken ct = default);

    /// <summary>Restores a soft-deleted workflow. Returns <c>true</c> if found and restored~ ♻️.</summary>
    Task<bool> RestoreAsync(Guid id, CancellationToken ct = default)
        => this.RestoreAsync(id, null, ct);

    /// <summary>Restores a soft-deleted workflow. Returns <c>true</c> if found and restored.</summary>
    Task<bool> RestoreAsync(Guid id, ChangeContext? change, CancellationToken ct = default);

    /// <summary>Gets a workflow by ID (active only). Returns <c>null</c> if not found or soft-deleted~ 🔍.</summary>
    Task<WorkflowDefinition?> GetByIdAsync(Guid id, CancellationToken ct = default);

    /// <summary>Gets a workflow by ID. If <paramref name="includeDeleted"/> is <c>true</c>, returns soft-deleted too~ 🔍.</summary>
    Task<WorkflowDefinition?> GetByIdAsync(Guid id, bool includeDeleted, CancellationToken ct = default);

    /// <summary>Gets a filtered, paginated list of workflows~ 📄.</summary>
    Task<PagedResult<WorkflowDefinition>> GetAllAsync(WorkflowFilter filter, Pagination pagination, CancellationToken ct = default);

    /// <summary>Searches workflows by name/description substring (case-insensitive, active only)~ 🔎.</summary>
    Task<IReadOnlyList<WorkflowDefinition>> SearchAsync(string query, CancellationToken ct = default);

    /// <summary>Checks whether an active workflow with the given ID exists~ ❓.</summary>
    Task<bool> ExistsAsync(Guid id, CancellationToken ct = default);
}

