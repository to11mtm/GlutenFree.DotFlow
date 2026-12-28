// <copyright file="SqlServerCompletionNotices.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Repositories;

using LinqToDB;
using LinqToDB.Async;
using LinqToDB.DataProvider.SqlServer;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.SqlServer.Data;
using Workflow.Persistence.SqlServer.Data.Entities;

/// <summary>SQL Server <see cref="ICompletionNotices"/>.</summary>
public sealed class SqlServerCompletionNotices : ICompletionNotices
{
    private const string Waiting = nameof(CompletionNoticeState.Waiting);
    private const string Delivered = nameof(CompletionNoticeState.Delivered);

    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="SqlServerCompletionNotices"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    public SqlServerCompletionNotices(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<CompletionNotice>> TakeDueAsync(string endpoint, DateTimeOffset now, TimeSpan lease, int limit, CancellationToken ct = default)
    {
        var time = now.ToUniversalTime();
        var until = (now + lease).ToUniversalTime();
        var token = Guid.NewGuid();
        return await _factory.RunAsync(
            async db =>
            {
                // Rows that another server is taking right now are skipped.
                var taken = await db.CompletionNotices
                    .AsSqlServer()
                    .WithRowLock()
                    .WithUpdLock()
                    .WithReadPast()
                    .Where(n => n.Endpoint == endpoint && n.State == Waiting && n.NextAttemptAt <= time)
                    .OrderBy(n => n.NextAttemptAt)
                    .Take(limit)
                    .Set(n => n.NextAttemptAt, until)
                    .Set(n => n.Attempts, n => n.Attempts + 1)
                    .Set(n => n.Lease, token)
                    .UpdateWithOutputAsync((_, notice) => notice)
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                return taken.OrderBy(n => n.CreatedAt).Select(n => n.ToNotice()).ToList();
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task MarkDeliveredAsync(Guid id, DateTimeOffset at, CancellationToken ct = default)
    {
        var key = id;
        var time = at.ToUniversalTime();
        await _factory.RunAsync(
            async db =>
            {
                await db.CompletionNotices
                    .Where(n => n.Id == key && n.State != Delivered)
                    .Set(n => n.State, Delivered)
                    .Set(n => n.DeliveredAt, time)
                    .Set(n => n.LastError, (string?)null)
                    .UpdateAsync(token: ct)
                    .ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task MarkFailedAsync(CompletionNotice notice, string error, DateTimeOffset? nextAttempt, CancellationToken ct = default)
    {
        var key = notice.Id;
        var lease = notice.Lease;
        var state = nextAttempt is null ? nameof(CompletionNoticeState.GivenUp) : Waiting;
        var next = (nextAttempt ?? notice.NextAttemptAt).ToUniversalTime();
        await _factory.RunAsync(
            async db =>
            {
                await db.CompletionNotices
                    .Where(n => n.Id == key && n.State == Waiting && n.Lease == lease)
                    .Set(n => n.State, state)
                    .Set(n => n.NextAttemptAt, next)
                    .Set(n => n.LastError, error)
                    .UpdateAsync(token: ct)
                    .ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool?> RetryAsync(Guid id, DateTimeOffset now, CancellationToken ct = default)
    {
        var key = id;
        var time = now.ToUniversalTime();
        return await _factory.RunAsync<bool?>(
            async db =>
            {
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
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<PagedResult<CompletionNotice>> ListAsync(CompletionNoticeState? state, string? endpoint, Pagination pagination, CancellationToken ct = default)
    {
        return await _factory.RunAsync(
            async db =>
            {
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
            },
            ct).ConfigureAwait(false);
    }
}
