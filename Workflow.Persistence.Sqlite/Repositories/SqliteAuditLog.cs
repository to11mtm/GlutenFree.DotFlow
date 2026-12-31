// <copyright file="SqliteAuditLog.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Repositories;

using LinqToDB;
using LinqToDB.Async;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Sqlite.Data;
using Workflow.Persistence.Sqlite.Data.Entities;

/// <summary>SQLite <see cref="IAuditLog"/>.</summary>
public sealed class SqliteAuditLog : IAuditLog
{
    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="SqliteAuditLog"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    public SqliteAuditLog(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public async Task RecordAsync(AuditEntry entry, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        await db.InsertAsync(AuditEntity.From(entry), token: ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<PagedResult<AuditRecord>> ListAsync(AuditFilter filter, Pagination pagination, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var query = db.AuditLog.AsQueryable();
        if (filter.Actor is { } actor)
        {
            query = query.Where(a => a.Actor == actor);
        }

        if (filter.Action is { } action)
        {
            query = query.Where(a => a.Action == action);
        }

        if (filter.TargetType is { } targetType)
        {
            query = query.Where(a => a.TargetType == targetType);
        }

        if (filter.CorrelationId is { } correlationId)
        {
            query = query.Where(a => a.CorrelationId == correlationId);
        }

        if (filter.TargetId is { } target)
        {
            var key = target.ToString();
            query = query.Where(a => a.TargetId == key);
        }

        // Stored as UTC in one fixed-width format, so text order is time order.
        if (filter.From is { } from)
        {
            var earliest = from.ToUniversalTime().ToString("O");
            query = query.Where(a => string.Compare(a.At, earliest, StringComparison.Ordinal) >= 0);
        }

        if (filter.To is { } to)
        {
            var latest = to.ToUniversalTime().ToString("O");
            query = query.Where(a => string.Compare(a.At, latest, StringComparison.Ordinal) <= 0);
        }

        var total = await query.CountAsync(token: ct).ConfigureAwait(false);
        var rows = await query
            .OrderByDescending(a => a.Id)
            .Skip(pagination.Skip)
            .Take(pagination.PageSize)
            .ToListAsync(token: ct)
            .ConfigureAwait(false);
        return new PagedResult<AuditRecord>(rows.Select(a => a.ToRecord()).ToList(), total, pagination.Page, pagination.PageSize);
    }
}
