// <copyright file="NatsWorkflowDocument.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Nats.Internal;

using Workflow.Core.Models;

/// <summary>
/// 📦 A workflow in the <c>WF_WORKFLOWS</c> KV bucket, with its current revision in full~ ✨
/// </summary>
/// <remarks>
/// NATS KV is a KV store not a SQL DB, so soft-delete semantics are implemented by storing <c>IsActive = false</c>
/// inside the document. The last four fields are null in documents written before revisions existed.
/// </remarks>
/// <param name="Definition">The current definition. Its own revision field is always null.</param>
/// <param name="IsActive">False when soft-deleted.</param>
/// <param name="CreatedAt">When the workflow was created.</param>
/// <param name="UpdatedAt">When it was last saved, deleted or restored.</param>
/// <param name="Revision">The current revision; null counts as 1.</param>
/// <param name="SavedAt">When the current revision was saved; null means <paramref name="UpdatedAt"/>.</param>
/// <param name="SavedBy">Who saved the current revision.</param>
/// <param name="Lineage">
/// Made at create and part of the revision keys, so that a workflow created again under a purged id can never see or
/// collide with a revision of the old one.
/// </param>
internal record NatsWorkflowDocument(
    WorkflowDefinition Definition,
    bool IsActive,
    string CreatedAt,
    string UpdatedAt,
    int? Revision = null,
    string? SavedAt = null,
    string? SavedBy = null,
    string? Lineage = null);

/// <summary>An earlier revision of a workflow, under its own key. Never changed.</summary>
internal record NatsWorkflowRevisionDocument(
    WorkflowDefinition Definition,
    string SavedAt,
    string? SavedBy);
