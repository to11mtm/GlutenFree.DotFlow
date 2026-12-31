// <copyright file="IAuditLog.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Abstractions;

using Workflow.Persistence.Models;

/// <summary>
/// The log of who changed what. Rows are only ever added. Workflow changes are written by the
/// <see cref="IWorkflowRepository"/> itself, in the transaction of the change.
/// </summary>
public interface IAuditLog
{
    /// <summary>Adds a row for something that isn't a workflow change.</summary>
    Task RecordAsync(AuditEntry entry, CancellationToken ct = default);

    /// <summary>Lists rows, newest first.</summary>
    Task<PagedResult<AuditRecord>> ListAsync(AuditFilter filter, Pagination pagination, CancellationToken ct = default);
}
