// <copyright file="PostgresAuditLog.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Repositories;

using LinqToDB;
using LinqToDB.Async;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Postgres.Data;
using Workflow.Persistence.Postgres.Data.Entities;

/// <summary>Postgres <see cref="IAuditLog"/>.</summary>
public sealed class PostgresAuditLog : IAuditLog
{
    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="PostgresAuditLog"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    public PostgresAuditLog(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public async Task RecordAsync(AuditEntry entry, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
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
            query = query.Where(a => a.TargetId == target);
        }

        if (filter.From is { } from)
        {
            var earliest = from.ToUniversalTime();
            query = query.Where(a => a.At >= earliest);
        }

        if (filter.To is { } to)
        {
            var latest = to.ToUniversalTime();
            query = query.Where(a => a.At <= latest);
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
