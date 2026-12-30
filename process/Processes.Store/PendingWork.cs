// <copyright file="PendingWork.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Store;

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Data;
using LinqToDB.DataProvider.PostgreSQL;

/// <summary>A task for which it is time to do something.</summary>
/// <param name="Tenant">Whose.</param>
/// <param name="Id">The task.</param>
public sealed record DueTask(string Tenant, Guid Id);

/// <summary>Something to send.</summary>
/// <param name="Id">Its id. It stays the same for every try.</param>
/// <param name="Tenant">Whose.</param>
/// <param name="Task">The task it is about.</param>
/// <param name="Json">Its content; see <see cref="TaskMessages"/>.</param>
/// <param name="Attempt">Which try this is, from 1.</param>
/// <param name="CreatedAt">Since when it waits.</param>
public sealed record OutgoingMessage(Guid Id, string Tenant, Guid Task, string Json, int Attempt, DateTimeOffset CreatedAt);

/// <summary>
/// Hands out work, for all tenants. Several workers and servers can take from it at once, and each piece goes to one of them. Whoever takes
/// something has it for a while; if they die, it is handed out again.
/// </summary>
/// <param name="database">The database.</param>
public sealed class PendingWork(ProcessesDatabase database)
{
    /// <summary>Takes tasks that have to be reminded of, or where it has to be looked up again who decides.</summary>
    /// <param name="limit">The most.</param>
    /// <param name="keepFor">How long the taker has. Changing the task sets when it is due next.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The tasks.</returns>
    public async Task<IReadOnlyList<DueTask>> TakeDueAsync(int limit, TimeSpan keepFor, DateTimeOffset now, CancellationToken ct = default)
    {
        var (at, until) = (now.ToUnixTimeMilliseconds(), (now + keepFor).ToUnixTimeMilliseconds());

        // Looking costs nothing, taking costs a transaction. Most of the time there is nothing.
        if (!await database.ReadAsync(db => db.Tasks.AnyAsync(t => t.NextAt <= at, ct)).ConfigureAwait(false))
        {
            return [];
        }

        return await database.WriteAsync(
            async db =>
            {
                // Named (a CTE), so that Postgres does it once. Inside a join it could run again and lock more than the limit.
                var due = db.Tasks.Where(t => t.NextAt <= at).OrderBy(t => t.NextAt).Take(limit).AsPostgreSQL().ForUpdateSkipLockedHint().Select(t => t.Id).AsCte();
                var taken = await db.Tasks.Join(due, t => t.Id, d => d, (t, d) => t).Set(t => t.NextAt, until)
                    .UpdateWithOutputAsync((before, after) => new { after.Tenant, after.Id }).ToListAsync(ct).ConfigureAwait(false);
                return taken.Select(t => new DueTask(t.Tenant, TaskStore.Id(t.Id))).ToList();
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>Takes messages that have to be sent.</summary>
    /// <param name="kind">Which kind.</param>
    /// <param name="limit">The most.</param>
    /// <param name="keepFor">How long the taker has to say what came of them.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The messages, the oldest first.</returns>
    public async Task<IReadOnlyList<OutgoingMessage>> TakeMessagesAsync(string kind, int limit, TimeSpan keepFor, DateTimeOffset now, CancellationToken ct = default)
    {
        var (at, until) = (now.ToUnixTimeMilliseconds(), (now + keepFor).ToUnixTimeMilliseconds());
        if (!await database.ReadAsync(db => db.Outbox.AnyAsync(m => m.Kind == kind && m.NextAt <= at, ct)).ConfigureAwait(false))
        {
            return [];
        }

        return await database.WriteAsync(
            async db =>
            {
                var due = db.Outbox.Where(m => m.Kind == kind && m.NextAt <= at).OrderBy(m => m.NextAt).Take(limit).AsPostgreSQL().ForUpdateSkipLockedHint().Select(m => m.Id).AsCte();
                var taken = await db.Outbox.Join(due, m => m.Id, d => d, (m, d) => m).Set(m => m.NextAt, until).Set(m => m.Attempts, m => m.Attempts + 1)
                    .UpdateWithOutputAsync((before, after) => after).ToListAsync(ct).ConfigureAwait(false);

                // What comes back from an update has no order.
                return taken.OrderBy(m => m.Id, StringComparer.Ordinal)
                    .Select(m => new OutgoingMessage(TaskStore.Id(m.Id), m.Tenant, TaskStore.Id(m.Task), m.Json, m.Attempts, TaskStore.Time(m.CreatedAt))).ToList();
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>Notes that messages were sent.</summary>
    /// <param name="ids">The messages.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public Task SentAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        var texts = ids.Select(TaskStore.Text).ToList();
        return texts.Count == 0 ? Task.CompletedTask : database.WriteAsync(db => db.Outbox.Where(m => texts.Contains(m.Id)).DeleteAsync(ct), ct);
    }

    /// <summary>Puts several messages in the place of one, all or none of it.</summary>
    /// <param name="message">The one that was taken.</param>
    /// <param name="kind">The kind of the new ones.</param>
    /// <param name="contents">Their contents.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>false</c> when somebody else did it already.</returns>
    public Task<bool> SplitAsync(OutgoingMessage message, string kind, IReadOnlyList<string> contents, DateTimeOffset now, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var (id, task, at) = (TaskStore.Text(message.Id), TaskStore.Text(message.Task), now.ToUnixTimeMilliseconds());
        var rows = contents.Select(c => new OutboxRow { Id = TaskStore.Text(Guid.CreateVersion7(now)), Tenant = message.Tenant, Task = task, Kind = kind, Json = c, CreatedAt = at, NextAt = at }).ToList();
        return database.WriteAsync(
            async db =>
            {
                if (await db.Outbox.Where(m => m.Id == id).DeleteAsync(ct).ConfigureAwait(false) == 0)
                {
                    return db.GiveUp(false);
                }

                if (rows.Count > 0)
                {
                    await db.Outbox.BulkCopyAsync(new BulkCopyOptions { BulkCopyType = BulkCopyType.MultipleRows }, rows, ct).ConfigureAwait(false);
                }

                return true;
            },
            ct);
    }

    /// <summary>Looks at a task later, because it can't be dealt with now.</summary>
    /// <param name="task">The task.</param>
    /// <param name="at">When.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public Task PostponeAsync(DueTask task, DateTimeOffset at, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        var (id, next) = (TaskStore.Text(task.Id), at.ToUnixTimeMilliseconds());
        return database.WriteAsync(db => db.Tasks.Where(t => t.Id == id && t.NextAt != null).Set(t => t.NextAt, next).UpdateAsync(ct), ct);
    }

    /// <summary>Tries something again that was given up.</summary>
    /// <param name="tenant">Whose.</param>
    /// <param name="message">The message.</param>
    /// <param name="now">The time. It is tried as long as a new one.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>false</c>: there is no such message, or it isn't given up.</returns>
    public Task<bool> AgainAsync(string tenant, Guid message, DateTimeOffset now, CancellationToken ct = default)
    {
        var (id, at) = (TaskStore.Text(message), now.ToUnixTimeMilliseconds());
        return database.WriteAsync(
            async db => await db.Outbox.Where(m => m.Id == id && m.Tenant == tenant && m.NextAt == null).Set(m => m.NextAt, at).Set(m => m.CreatedAt, at).Set(m => m.Attempts, 0).UpdateAsync(ct).ConfigureAwait(false) == 1,
            ct);
    }

    /// <summary>Notes that a message couldn't be sent.</summary>
    /// <param name="id">The message.</param>
    /// <param name="error">Why. Without secrets: administrators see it.</param>
    /// <param name="again">When to try again; <c>null</c>: give up, and keep it for administrators.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public Task FailedAsync(Guid id, string error, DateTimeOffset? again, CancellationToken ct = default)
    {
        var (text, at, why) = (TaskStore.Text(id), again?.ToUnixTimeMilliseconds(), error.Replace('\0', ' '));
        return database.WriteAsync(db => db.Outbox.Where(m => m.Id == text).Set(m => m.NextAt, at).Set(m => m.LastError, why).UpdateAsync(ct), ct);
    }

    /// <summary>Lists messages that were given up.</summary>
    /// <param name="tenant">Whose.</param>
    /// <param name="limit">The most.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The messages with why they failed, the newest first.</returns>
    public Task<List<(OutgoingMessage Message, string? Error)>> GivenUpAsync(string tenant, int limit, CancellationToken ct = default) => database.ReadAsync(async db =>
        (await db.Outbox.Where(m => m.Tenant == tenant && m.NextAt == null).OrderByDescending(m => m.Id).Take(limit).ToListAsync(ct).ConfigureAwait(false))
            .ConvertAll(m => (new OutgoingMessage(TaskStore.Id(m.Id), m.Tenant, TaskStore.Id(m.Task), m.Json, m.Attempts, TaskStore.Time(m.CreatedAt)), m.LastError)));
}
