// <copyright file="PostgresCompletionNotices.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Repositories;

using LinqToDB;
using LinqToDB.Async;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Postgres.Data;
using Workflow.Persistence.Postgres.Data.Entities;

/// <summary>Postgres <see cref="ICompletionNotices"/>.</summary>
public sealed class PostgresCompletionNotices : ICompletionNotices
{
    private const string Waiting = nameof(CompletionNoticeState.Waiting);
    private const string Delivered = nameof(CompletionNoticeState.Delivered);

    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="PostgresCompletionNotices"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    public PostgresCompletionNotices(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<CompletionNotice>> TakeDueAsync(string endpoint, DateTimeOffset now, TimeSpan lease, int limit, CancellationToken ct = default)
    {
        var time = now.ToUniversalTime();
        var until = (now + lease).ToUniversalTime();
        await using var db = _factory.Create();
        var due = await db.CompletionNotices
            .Where(n => n.Endpoint == endpoint && n.State == Waiting && n.NextAttemptAt <= time)
            .OrderBy(n => n.NextAttemptAt)
            .Take(limit)
            .ToListAsync(token: ct)
            .ConfigureAwait(false);

        var taken = new List<CompletionNotice>();
        foreach (var notice in due)
        {
            // Still due: another node may have read the same rows.
            var token = Guid.NewGuid();
            var updated = await db.CompletionNotices
                .Where(n => n.Id == notice.Id && n.State == Waiting && n.NextAttemptAt <= time)
                .Set(n => n.NextAttemptAt, until)
                .Set(n => n.Attempts, n => n.Attempts + 1)
                .Set(n => n.Lease, token)
                .UpdateAsync(token: ct)
                .ConfigureAwait(false);
            if (updated == 1
                && await db.CompletionNotices.FirstOrDefaultAsync(n => n.Id == notice.Id && n.Lease == token, token: ct).ConfigureAwait(false) is { } mine)
            {
                taken.Add(mine.ToNotice());
            }
        }

        return taken;
    }

    /// <inheritdoc/>
    public async Task MarkDeliveredAsync(Guid id, DateTimeOffset at, CancellationToken ct = default)
    {
        var key = id;
        var time = at.ToUniversalTime();
        await using var db = _factory.Create();
        await db.CompletionNotices
            .Where(n => n.Id == key && n.State != Delivered)
            .Set(n => n.State, Delivered)
            .Set(n => n.DeliveredAt, time)
            .Set(n => n.LastError, (string?)null)
            .UpdateAsync(token: ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task MarkFailedAsync(CompletionNotice notice, string error, DateTimeOffset? nextAttempt, CancellationToken ct = default)
    {
        var key = notice.Id;
        var lease = notice.Lease;
        var state = nextAttempt is null ? nameof(CompletionNoticeState.GivenUp) : Waiting;
        var next = (nextAttempt ?? notice.NextAttemptAt).ToUniversalTime();
        await using var db = _factory.Create();
        await db.CompletionNotices
            .Where(n => n.Id == key && n.State == Waiting && n.Lease == lease)
            .Set(n => n.State, state)
            .Set(n => n.NextAttemptAt, next)
            .Set(n => n.LastError, error)
            .UpdateAsync(token: ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool?> RetryAsync(Guid id, DateTimeOffset now, CancellationToken ct = default)
    {
        var key = id;
        var time = now.ToUniversalTime();
        await using var db = _factory.Create();
        var updated = await db.CompletionNotices
            .Where(n => n.Id == key && n.State != Delivered)
            .Set(n => n.State, Waiting)
            .Set(n => n.NextAttemptAt, time)
            .Set(n => n.Since, time)
            .Set(n => n.Attempts, 0)
            .Set(n => n.Lease, (Guid?)null)
            .UpdateAsync(token: ct)
            .ConfigureAwait(false);
        if (updated == 1)
        {
            return true;
        }

        return await db.CompletionNotices.AnyAsync(n => n.Id == key, token: ct).ConfigureAwait(false) ? false : null;
    }

    /// <inheritdoc/>
    public async Task<PagedResult<CompletionNotice>> ListAsync(CompletionNoticeState? state, string? endpoint, Pagination pagination, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var query = db.CompletionNotices.AsQueryable();
        if (state is { } wanted)
        {
            var name = wanted.ToString();
            query = query.Where(n => n.State == name);
        }

        if (endpoint is not null)
        {
            query = query.Where(n => n.Endpoint == endpoint);
        }

        var total = await query.CountAsync(token: ct).ConfigureAwait(false);
        var rows = await query
            .OrderByDescending(n => n.CreatedAt)
            .ThenBy(n => n.Id)
            .Skip(pagination.Skip)
            .Take(pagination.PageSize)
            .ToListAsync(token: ct)
            .ConfigureAwait(false);
        return new PagedResult<CompletionNotice>(rows.Select(n => n.ToNotice()).ToList(), total, pagination.Page, pagination.PageSize);
    }
}
