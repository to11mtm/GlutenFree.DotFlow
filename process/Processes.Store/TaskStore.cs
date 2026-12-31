// <copyright file="TaskStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Store;

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Data;
using LinqToDB.DataProvider.PostgreSQL;
using LinqToDB.Mapping;
using Processes.Core;
using TaskStatus = Processes.Core.TaskStatus;

/// <summary>A task to keep.</summary>
/// <param name="Id">Its id. Make it with <see cref="Guid.CreateVersion7()"/>, so that new ones are next to each other in the index.</param>
/// <param name="Client">The system that asks.</param>
/// <param name="Key">That system's own name for it. The same name again is the same task.</param>
/// <param name="Type">Its type.</param>
/// <param name="TypeVersion">The version of the type.</param>
/// <param name="Rules">The rules of that version.</param>
/// <param name="Content">What the caller sent, as it was sent.</param>
/// <param name="Fingerprint">The fingerprint of what people see.</param>
/// <param name="Title">The headline, for lists.</param>
/// <param name="Summary">One sentence, for lists and mails.</param>
public sealed record NewTask(Guid Id, string Client, string Key, string Type, int TypeVersion, TaskRules Rules, string Content, string Fingerprint, string Title, string Summary)
{
    /// <summary>Gets for whom it is asked.</summary>
    public PersonRef? Asker { get; init; }

    /// <summary>Gets what it is about, if others can be about the same.</summary>
    public string? Subject { get; init; }

    /// <summary>Gets its place among those.</summary>
    public long? Order { get; init; }

    /// <summary>Gets where the answer goes. It is a secret: encrypt it.</summary>
    public string? AnswerTo { get; init; }

    /// <summary>Gets the caller's reference.</summary>
    public string? CorrelationId { get; init; }
}

/// <summary>What came of a new task.</summary>
/// <param name="Outcome">What.</param>
/// <param name="Id">The task: the new one, the one that has this key, or the one that is in the way.</param>
public sealed record CreateResult(CreateOutcome Outcome, Guid Id);

/// <summary>What came of a new task.</summary>
public enum CreateOutcome
{
    /// <summary>It is there and people can decide.</summary>
    Opened,

    /// <summary>It is there and waits for an earlier one about the same subject.</summary>
    Queued,

    /// <summary>It is there, and is replaced already by a newer one that came first.</summary>
    Replaced,

    /// <summary>It was there before: the same key with the same content.</summary>
    SameAsBefore,

    /// <summary>The key is used for something else. Nothing was kept.</summary>
    KeyInUse,

    /// <summary>There can be only one about this subject at a time. Nothing was kept.</summary>
    SubjectInUse,

    /// <summary>A later one about this subject was started already. Nothing was kept.</summary>
    TooLate,

    /// <summary>The type doesn't say what to do with several about one subject. Nothing was kept.</summary>
    SubjectRuleMissing,
}

/// <summary>A task with what the caller sent.</summary>
/// <param name="Id">Its id.</param>
/// <param name="Client">The system that asked.</param>
/// <param name="Task">The task.</param>
/// <param name="Events">What happened to it.</param>
/// <param name="Title">The headline.</param>
/// <param name="Summary">One sentence.</param>
/// <param name="Content">What the caller sent.</param>
/// <param name="AnswerTo">Where the answer goes, encrypted.</param>
/// <param name="CorrelationId">The caller's reference.</param>
public sealed record StoredTask(Guid Id, string Client, TaskState Task, IReadOnlyList<TaskEvent> Events, string Title, string Summary, string Content, string? AnswerTo, string? CorrelationId);

/// <summary>What came of a change.</summary>
/// <param name="Task">The task afterwards; <c>null</c>: there is none.</param>
/// <param name="Refused">Why nothing happened.</param>
/// <param name="Events">What happened.</param>
public sealed record ChangeResult(TaskState? Task, Refusal? Refused, IReadOnlyList<TaskEvent> Events);

/// <summary>A task in a list.</summary>
/// <param name="Id">Its id.</param>
/// <param name="Type">Its type.</param>
/// <param name="Title">The headline.</param>
/// <param name="Summary">One sentence.</param>
/// <param name="Status">Where it is.</param>
/// <param name="Asker">Who asked.</param>
/// <param name="CreatedAt">When.</param>
/// <param name="DueAt">When it is late.</param>
public sealed record TaskLine(Guid Id, string Type, string Title, string Summary, TaskStatus Status, PersonRef? Asker, DateTimeOffset CreatedAt, DateTimeOffset? DueAt);

/// <summary>A piece of a list.</summary>
/// <param name="Lines">The tasks.</param>
/// <param name="Next">Where the next piece starts; <c>null</c>: this is the end.</param>
public sealed record TaskPage(IReadOnlyList<TaskLine> Lines, string? Next);

/// <summary>
/// Keeps the tasks of one tenant. Each change is one transaction: the events, the lists made from them, and what has to be sent.
/// </summary>
/// <remarks>
/// <para>Whoever changes something locks first the subject, if there is one, and then the task. Always in this order, so they can't block each
/// other for good.</para>
/// <para>What belongs together is read and written in one statement, never row by row: every statement is a trip to the database.</para>
/// </remarks>
/// <param name="database">The database.</param>
/// <param name="tenant">Whose tasks.</param>
public sealed class TaskStore(ProcessesDatabase database, string tenant)
{
    /// <summary>The most tasks in one piece of a list.</summary>
    public const int LongestPage = 200;

    private const string StoppedReason = "One before it was rejected.";

    /// <summary>Keeps a new task, and lets people decide if it is its turn.</summary>
    /// <param name="task">The task.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What came of it. The same call again gives the same task.</returns>
    public Task<CreateResult> CreateAsync(NewTask task, DateTimeOffset now, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        foreach (var text in new[] { task.Client, task.Key, task.Type, task.Subject, task.CorrelationId, task.Content })
        {
            // Postgres can't keep it, and SQLite would: refuse it on both.
            if (text?.Contains('\0', StringComparison.Ordinal) == true)
            {
                throw new ArgumentException("A text contains the character U+0000.", nameof(task));
            }
        }

        var key = new KeyRow { Tenant = tenant, Client = task.Client, Key = task.Key, Task = Text(task.Id), Fingerprint = Same(task) };
        return database.WriteAsync(
            async db =>
            {
                // Waits for another call with this key that isn't finished, and then finds its row.
                if (await db.Keys.InsertOrUpdateAsync(
                    () => new KeyRow { Tenant = key.Tenant, Client = key.Client, Key = key.Key, Task = key.Task, Fingerprint = key.Fingerprint },
                    null,
                    ct).ConfigureAwait(false) == 0)
                {
                    var before = await db.Keys.FirstAsync(k => k.Tenant == key.Tenant && k.Client == key.Client && k.Key == key.Key, ct).ConfigureAwait(false);
                    return db.GiveUp(new CreateResult(before.Fingerprint == key.Fingerprint ? CreateOutcome.SameAsBefore : CreateOutcome.KeyInUse, Id(before.Task)));
                }

                var rule = task.Rules.SameSubject;
                var plan = task.Subject is null
                    ? new SubjectPlan(SubjectStart.Opens, [])
                    : SubjectOrder.Arrive(rule, true, task.Order, await this.LockSubjectAsync(db, rule, task.Type, task.Subject, now, ct).ConfigureAwait(false));
                if (plan.Start is SubjectStart.Refused or SubjectStart.TooLate or SubjectStart.NotSaid)
                {
                    var why = plan.Start switch { SubjectStart.Refused => CreateOutcome.SubjectInUse, SubjectStart.TooLate => CreateOutcome.TooLate, _ => CreateOutcome.SubjectRuleMissing };
                    return db.GiveUp(new CreateResult(why, plan.Other ?? Guid.Empty));
                }

                var created = new TaskCreated(now, task.Asker, task.Type, task.TypeVersion, task.Rules, task.Subject, task.Order, task.Fingerprint);
                IReadOnlyList<TaskEvent> events = plan.Start switch
                {
                    SubjectStart.Opens => [created, new TaskOpened(now)],
                    SubjectStart.IsReplaced => [created, new TaskReplaced(now, plan.Other!.Value)],
                    _ => [created],
                };

                await db.Content.InsertAsync(
                    () => new ContentRow { Task = key.Task, Content = task.Content, AnswerTo = task.AnswerTo, CorrelationId = task.CorrelationId },
                    ct).ConfigureAwait(false);
                var changes = new List<Change> { new(task.Id, null, events, 0, task.AnswerTo is not null) { Client = task.Client, Title = Clean(task.Title), Summary = Clean(task.Summary) } };
                foreach (var old in await LoadAsync(db, plan.Replaces, ct).ConfigureAwait(false))
                {
                    changes.Add(old.With(TaskDecisions.Replace(old.Before!, task.Id, now).Events));
                }

                await this.SaveAsync(db, changes, now, ct).ConfigureAwait(false);
                return new CreateResult(plan.Start switch { SubjectStart.Opens => CreateOutcome.Opened, SubjectStart.Waits => CreateOutcome.Queued, _ => CreateOutcome.Replaced }, task.Id);
            },
            ct);
    }

    /// <summary>Changes a task. Of many who do it at once, each sees what those before it did.</summary>
    /// <param name="id">The task.</param>
    /// <param name="decide">Says what happens, from <see cref="TaskDecisions"/>. It can be called more than once, and must not do anything else.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What came of it.</returns>
    public async Task<ChangeResult> ChangeAsync(Guid id, Func<TaskState, Result> decide, DateTimeOffset now, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(decide);
        var (result, subject) = await this.TryChangeAsync(id, null, decide, now, ct).ConfigureAwait(false);

        // It has a subject, which has to be locked before the task. Most have none, and those are spared the extra trip.
        return result ?? (await this.TryChangeAsync(id, subject, decide, now, ct).ConfigureAwait(false)).Result!;
    }

    /// <summary>Reads a task with everything about it.</summary>
    /// <param name="id">The task.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The task; <c>null</c>: there is none.</returns>
    public Task<StoredTask?> ReadAsync(Guid id, CancellationToken ct = default) => database.ReadAsync(async db =>
    {
        var text = Text(id);
        var found = await db.Tasks.Where(t => t.Id == text && t.Tenant == tenant)
            .Join(db.Content, t => t.Id, c => c.Task, (t, c) => new { t.Client, t.Title, t.Summary, Content = c })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (found is null)
        {
            return null;
        }

        var events = await db.Events.Where(e => e.Task == text).OrderBy(e => e.Version).Select(e => new { e.Name, e.Json }).ToListAsync(ct).ConfigureAwait(false);
        var read = events.ConvertAll(e => TaskEventJson.Read(e.Name, e.Json));
        return new StoredTask(id, found.Client, TaskState.From(read), read, found.Title, found.Summary, found.Content.Content, found.Content.AnswerTo, found.Content.CorrelationId);
    });

    /// <summary>Finds tasks that aren't over and name a person.</summary>
    /// <param name="person">The person.</param>
    /// <param name="limit">The most tasks.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The tasks.</returns>
    public Task<List<Guid>> NamingAsync(PersonRef person, int limit, CancellationToken ct = default) => database.ReadAsync(async db =>
        (await db.People.Where(p => (p.Role == TaskPersonRow.Asked || p.Role == TaskPersonRow.Counts) && p.Provider == person.Provider && p.Id == person.Id)
            .Join(db.Tasks.Where(t => t.Tenant == tenant && t.Status <= (int)TaskStatus.Open), p => p.Task, t => t.Id, (p, t) => t.Id)
            .Distinct().Take(limit).ToListAsync(ct).ConfigureAwait(false)).ConvertAll(Id));

    /// <summary>Lists what somebody can decide, the most urgent first.</summary>
    /// <param name="actor">Who, with their groups and those they stand in for.</param>
    /// <param name="limit">The most tasks.</param>
    /// <param name="after">Where the last piece ended.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The tasks.</returns>
    public Task<TaskPage> InboxAsync(Actor actor, int limit = 50, string? after = null, CancellationToken ct = default)
        => database.ReadAsync(async db =>
        {
            var tasks = this.CanDecide(db, actor);
            if (after is not null)
            {
                var (due, last) = Position(after);
                tasks = tasks.Where(t => t.DueAt > due || (t.DueAt == due && string.Compare(t.Id, last, StringComparison.Ordinal) > 0));
            }

            return await PageAsync(tasks.OrderBy(t => t.DueAt).ThenBy(t => t.Id), limit, t => t.DueAt ?? 0, ct).ConfigureAwait(false);
        });

    /// <summary>Counts what somebody can decide.</summary>
    /// <param name="actor">Who.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many.</returns>
    public Task<int> InboxCountAsync(Actor actor, CancellationToken ct = default) => database.ReadAsync(db => this.CanDecide(db, actor).CountAsync(ct));

    /// <summary>Lists what somebody asked for, the newest first.</summary>
    /// <param name="person">Who.</param>
    /// <param name="limit">The most tasks.</param>
    /// <param name="after">Where the last piece ended.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The tasks.</returns>
    public Task<TaskPage> AskedByAsync(PersonRef person, int limit = 50, string? after = null, CancellationToken ct = default)
        => database.ReadAsync(db => NewestAsync(db.Tasks.Where(t => t.Tenant == tenant && t.AskerProvider == person.Provider && t.AskerId == person.Id), limit, after, ct));

    /// <summary>Lists what somebody answered, the newest first.</summary>
    /// <param name="person">Who.</param>
    /// <param name="limit">The most tasks.</param>
    /// <param name="after">Where the last piece ended.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The tasks.</returns>
    public Task<TaskPage> AnsweredByAsync(PersonRef person, int limit = 50, string? after = null, CancellationToken ct = default)
        => database.ReadAsync(db => NewestAsync(
            db.Tasks.Where(t => t.Tenant == tenant && db.People.Any(p => p.Task == t.Id && p.Role == TaskPersonRow.Answered && p.Provider == person.Provider && p.Id == person.Id)),
            limit,
            after,
            ct));

    /// <summary>Lists open tasks that nobody can decide any more, for administrators.</summary>
    /// <param name="limit">The most tasks.</param>
    /// <param name="after">Where the last piece ended.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The tasks.</returns>
    public Task<TaskPage> StuckAsync(int limit = 50, string? after = null, CancellationToken ct = default)
        => database.ReadAsync(db => NewestAsync(db.Tasks.Where(t => t.Tenant == tenant && t.Stuck), limit, after, ct));

    /// <summary>Lists the open tasks that name a person, to look up again who decides when they leave.</summary>
    /// <param name="person">Who.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The tasks.</returns>
    public Task<List<Guid>> NamingAsync(PersonRef person, CancellationToken ct = default) => database.ReadAsync(async db =>
        (await db.People.Where(p => p.Id == person.Id && p.Provider == person.Provider && p.Role == TaskPersonRow.Asked)
            .Join(db.Tasks.Where(t => t.Tenant == tenant), p => p.Task, t => t.Id, (p, t) => t.Id)
            .ToListAsync(ct).ConfigureAwait(false)).ConvertAll(Id));

    /// <summary>Lists the tasks of a type that haven't ended, to use a new version for them.</summary>
    /// <param name="type">The type.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The tasks.</returns>
    public Task<List<Guid>> OpenOfTypeAsync(string type, CancellationToken ct = default) => database.ReadAsync(async db =>
        (await db.Tasks.Where(t => t.Tenant == tenant && t.Type == type && t.Status <= (int)TaskStatus.Open).Select(t => t.Id).ToListAsync(ct).ConfigureAwait(false)).ConvertAll(Id));

    internal static string Text(Guid id) => id.ToString("N");

    internal static Guid Id(string text) => Guid.ParseExact(text, "N");

    internal static DateTimeOffset Time(long at) => DateTimeOffset.FromUnixTimeMilliseconds(at);

    private static string Clean(string text) => text.Replace('\0', ' ');

    // What makes a second call the same one.
    private static string Same(NewTask task)
    {
        var parts = new[] { task.Type, task.Subject, task.Order?.ToString(CultureInfo.InvariantCulture), task.Content, task.Asker?.Provider, task.Asker?.Id, task.CorrelationId };
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', parts.Select(p => p is null ? "-" : "+" + p)))));
    }

    private static (long Time, string Id) Position(string after)
    {
        var at = after.IndexOf('.', StringComparison.Ordinal);
        return at > 0 && long.TryParse(after.AsSpan(0, at), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var time)
            ? (time, after[(at + 1)..])
            : throw new ArgumentException("This isn't a place in the list.", nameof(after));
    }

    private static async Task<TaskPage> PageAsync(IQueryable<TaskRow> tasks, int limit, Func<TaskRow, long> by, CancellationToken ct)
    {
        var most = Math.Clamp(limit, 1, LongestPage);
        var rows = await tasks.Take(most + 1).ToListAsync(ct).ConfigureAwait(false);
        var next = rows.Count > most ? string.Create(CultureInfo.InvariantCulture, $"{by(rows[most - 1])}.{rows[most - 1].Id}") : null;
        var lines = rows.Take(most).Select(t => new TaskLine(
            Id(t.Id),
            t.Type,
            t.Title,
            t.Summary,
            (TaskStatus)t.Status,
            t.AskerId is null ? null : new PersonRef(t.AskerProvider!, t.AskerId),
            Time(t.CreatedAt),
            t.DueAt is { } due ? Time(due) : null));
        return new TaskPage([.. lines], next);
    }

    // Ids of version 7 start with the time, so they are in the order of creation.
    private static Task<TaskPage> NewestAsync(IQueryable<TaskRow> tasks, int limit, string? after, CancellationToken ct)
    {
        if (after is not null)
        {
            var (_, last) = Position(after);
            tasks = tasks.Where(t => string.Compare(t.Id, last, StringComparison.Ordinal) < 0);
        }

        return PageAsync(tasks.OrderByDescending(t => t.Id), limit, t => t.CreatedAt, ct);
    }

    // All in one query, however many.
    private static async Task<List<Change>> LoadAsync(Db db, IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var texts = ids.Select(Text).ToList();
        var rows = await db.Events.Where(e => texts.Contains(e.Task))
            .Join(db.Content, e => e.Task, c => c.Task, (e, c) => new { e.Task, e.Version, e.Name, e.Json, HasCaller = c.AnswerTo != null })
            .OrderBy(e => e.Task).ThenBy(e => e.Version)
            .ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.GroupBy(r => r.Task).Select(g =>
        {
            var events = g.Select(e => TaskEventJson.Read(e.Name, e.Json)).ToList();
            return new Change(Id(g.Key), TaskState.From(events), events, events.Count, g.First().HasCaller);
        })];
    }

    // The same text, but the database can only go from here to the other side, not back. SQLite can't know that there are few places, and
    // would combine them with all open tasks first (80 ms instead of 8).
    [Sql.Expression("({0} || '')", ServerSideOnly = true, IsNullable = Sql.IsNullableType.NotNullable)]
    private static string OneWay(string text) => throw new InvalidOperationException("Only for the database.");

    // The places somebody can take go in as one small table. Don't build a condition for each in a loop: when two of them are equal in the
    // first call, linq2db (6.3 and 6.6) keeps one parameter for both, and later calls ask about the wrong person.
    private IQueryable<TaskRow> CanDecide(Db db, Actor actor)
    {
        var self = actor.Person;
        var places = actor.StandsInFor.Prepend(actor.Self)
            .SelectMany(s => s.Groups.Select(g => new Place { Role = TaskPersonRow.AskedGroup, Provider = g.Provider, Id = g.Id, ForProvider = s.Person.Provider, ForId = s.Person.Id })
                .Prepend(new Place { Role = TaskPersonRow.Asked, Provider = s.Person.Provider, Id = s.Person.Id, ForProvider = s.Person.Provider, ForId = s.Person.Id }))
            .ToList();

        // From the places to the tasks: a person has few places, and finished tasks pile up for years.
        return db.People.Join(places.AsQueryable(db), p => new { p.Role, p.Provider, p.Id }, m => new { m.Role, m.Provider, m.Id }, (p, m) => new { p.Task, m.ForProvider, m.ForId })
            .Join(db.Tasks, a => OneWay(a.Task), t => t.Id, (a, t) => new { a.ForProvider, a.ForId, Task = t })
            .Where(x => x.Task.Tenant == tenant && x.Task.Status == (int)TaskStatus.Open
                && (x.Task.AskerId == null || !x.Task.NotTheAsker
                    || ((x.Task.AskerProvider != x.ForProvider || x.Task.AskerId != x.ForId) && (x.Task.AskerProvider != self.Provider || x.Task.AskerId != self.Id)))
                && !db.People.Any(o => o.Task == x.Task.Id && o.Role == TaskPersonRow.Out && o.Provider == x.ForProvider && o.Id == x.ForId)
                && !db.People.Any(p => p.Task == x.Task.Id && p.Role == TaskPersonRow.Counts && p.Provider == self.Provider && p.Id == self.Id))
            .Select(x => x.Task)
            .Distinct();
    }

    // Holds the subject until the end of the transaction, and says what matters of the others about it.
    private async Task<List<SubjectTask>> LockSubjectAsync(Db db, SameSubject rule, string type, string subject, DateTimeOffset now, CancellationToken ct)
    {
        var at = now.ToUnixTimeMilliseconds();
        await db.Subjects.InsertOrUpdateAsync(
            () => new SubjectRow { Tenant = tenant, Type = type, Subject = subject, TouchedAt = at },
            s => new SubjectRow { TouchedAt = at },
            ct).ConfigureAwait(false);

        var all = db.Tasks.Where(t => t.Tenant == tenant && t.Type == type && t.Subject == subject);
        var waits = rule.WaitForTheWork;
        var open = await all.Where(t => t.Status <= (int)TaskStatus.Open || (waits && t.Status == (int)TaskStatus.Decided && t.Agreed && !t.WorkFinished))
            .Concat(all.Where(t => t.SortOrder != null && (t.Status == (int)TaskStatus.Open || t.Status == (int)TaskStatus.Decided)).OrderByDescending(t => t.SortOrder).Take(1))
            .Select(t => new { t.Id, t.Status, t.SortOrder, t.CreatedAt, t.Agreed, t.WorkFinished })
            .ToListAsync(ct).ConfigureAwait(false);
        return [.. open.DistinctBy(t => t.Id).Select(t => new SubjectTask(Id(t.Id), (TaskStatus)t.Status, t.SortOrder, Time(t.CreatedAt), t.Agreed, t.WorkFinished))];
    }

    private Task<(ChangeResult? Result, string? Subject)> TryChangeAsync(Guid id, string? locked, Func<TaskState, Result> decide, DateTimeOffset now, CancellationToken ct)
        => database.WriteAsync<(ChangeResult? Result, string? Subject)>(
            async db =>
            {
                var text = Text(id);
                List<SubjectTask>? others = null;
                SameSubject? rule = null;
                if (locked is not null)
                {
                    // The rule and the type never change, so they can be read before the lock.
                    var before = (await LoadAsync(db, [id], ct).ConfigureAwait(false))[0].Before!;
                    rule = before.Rules.SameSubject;
                    others = await this.LockSubjectAsync(db, rule, before.Type, locked, now, ct).ConfigureAwait(false);
                }

                var row = await db.Tasks.Where(t => t.Id == text && t.Tenant == tenant).Select(t => new { t.Id, t.Subject }).AsPostgreSQL().ForUpdateHint().FirstOrDefaultAsync(ct).ConfigureAwait(false);
                if (row is null)
                {
                    return db.GiveUp((new ChangeResult(null, null, []), (string?)null));
                }

                if (row.Subject is not null && locked is null)
                {
                    return db.GiveUp(((ChangeResult?)null, (string?)row.Subject));
                }

                var task = (await LoadAsync(db, [id], ct).ConfigureAwait(false))[0];
                var result = decide(task.Before!);
                if (result.Refused is not null || result.Events.Count == 0)
                {
                    return db.GiveUp((new ChangeResult(task.Before, result.Refused, []), (string?)null));
                }

                var changed = task.With(result.Events);
                var changes = new List<Change> { changed };
                if (others is not null)
                {
                    others = [.. others.Where(o => o.Id != id), SubjectTask.Of(id, changed.After)];
                    var stopped = SubjectOrder.StoppedBy(rule!, SubjectTask.Of(id, changed.After), others);
                    if (!task.Before!.HasEnded && stopped.Count > 0)
                    {
                        changes.AddRange((await LoadAsync(db, stopped, ct).ConfigureAwait(false)).Select(s => s.With([new TaskWithdrawn(now, null, StoppedReason)])));
                    }
                    else if (SubjectOrder.Next(rule!, others) is { } next && next != id)
                    {
                        changes.AddRange((await LoadAsync(db, [next], ct).ConfigureAwait(false)).Select(n => n.With([new TaskOpened(now)])));
                    }
                }

                await this.SaveAsync(db, changes, now, ct).ConfigureAwait(false);
                return (new ChangeResult(changed.After, null, result.Events), null);
            },
            ct);

    // Writes what changed: the events, the lists and the messages, each in one statement for all tasks.
    private async Task SaveAsync(Db db, IReadOnlyList<Change> changes, DateTimeOffset now, CancellationToken ct)
    {
        var at = now.ToUnixTimeMilliseconds();
        var events = new List<EventRow>();
        var people = new List<TaskPersonRow>();
        var redo = new List<string>();
        var messages = new List<OutboxRow>();
        foreach (var change in changes)
        {
            var id = Text(change.Id);
            events.AddRange(change.All.Skip(change.Known).Select((e, i) =>
            {
                var (name, json) = TaskEventJson.Write(e);
                return new EventRow { Task = id, Version = change.Known + i + 1, Name = name, At = e.At.ToUnixTimeMilliseconds(), Json = json };
            }));

            var who = People(id, change.After);
            if (change.Before is null)
            {
                people.AddRange(who);
            }
            else if (!who.Select(Key).ToHashSet().SetEquals(People(id, change.Before).Select(Key)))
            {
                redo.Add(id);
                people.AddRange(who);
            }

            messages.AddRange(TaskMessages.From(change.Id, change.After, change.All, change.All.Count - change.Known, change.HasCaller).Select(m => new OutboxRow
            {
                Id = Text(Guid.CreateVersion7(now)),
                Tenant = tenant,
                Task = id,
                Kind = m.Kind,
                Json = m.Json,
                CreatedAt = at,
                NextAt = at,
            }));
        }

        var several = new BulkCopyOptions { BulkCopyType = BulkCopyType.MultipleRows };
        await db.Events.BulkCopyAsync(several, events, ct).ConfigureAwait(false);
        if (redo.Count > 0)
        {
            await db.People.Where(p => redo.Contains(p.Task)).DeleteAsync(ct).ConfigureAwait(false);
        }

        if (people.Count > 0)
        {
            await db.People.BulkCopyAsync(several, people, ct).ConfigureAwait(false);
        }

        if (messages.Count > 0)
        {
            await db.Outbox.BulkCopyAsync(several, messages, ct).ConfigureAwait(false);
        }

        // Those that were stopped together all change the same way, and there can be many. Others are one or two.
        foreach (var same in changes.GroupBy(c => c.Before is null ? null : new Facts(c.After, c.All.Count - c.Known)))
        {
            if (same.Key is not { } facts)
            {
                await db.InsertAsync(this.Row(same.Single()), token: ct).ConfigureAwait(false);
                continue;
            }

            var ids = same.Select(c => Text(c.Id)).ToList();
            await db.Tasks.Where(t => ids.Contains(t.Id))
                .Set(t => t.Status, (int)facts.Status)
                .Set(t => t.Version, t => t.Version + facts.New)
                .Set(t => t.Agreed, facts.Agreed)
                .Set(t => t.WorkFinished, facts.WorkFinished)
                .Set(t => t.Stuck, facts.Stuck)
                .Set(t => t.DueAt, facts.DueAt)
                .Set(t => t.NextAt, facts.NextAt)
                .UpdateAsync(ct).ConfigureAwait(false);
        }

        static (int Role, string Provider, string Id) Key(TaskPersonRow p) => (p.Role, p.Provider, p.Id);
    }

    private static List<TaskPersonRow> People(string id, TaskState task)
    {
        TaskPersonRow Row(int role, PersonRef person) => new() { Task = id, Role = role, Provider = person.Provider, Id = person.Id };
        var rows = task.Answers.Select(a => a.By).Distinct().Select(p => Row(TaskPersonRow.Answered, p)).ToList();
        if (task.Status == TaskStatus.Open)
        {
            rows.AddRange(task.StillAsked.Select(p => Row(TaskPersonRow.Asked, p)));
            rows.AddRange(task.Who.Groups.Select(g => new TaskPersonRow { Task = id, Role = TaskPersonRow.AskedGroup, Provider = g.Provider, Id = g.Id }));
            rows.AddRange(task.NotAnyMore.Select(p => Row(TaskPersonRow.Out, p)));
            rows.AddRange(task.Answers.Where(a => a.Counts).Select(a => a.By).Distinct().Select(p => Row(TaskPersonRow.Counts, p)));
        }

        return rows;
    }

    private TaskRow Row(Change change)
    {
        var task = change.After;
        var facts = new Facts(task, change.All.Count);
        return new TaskRow
        {
            Id = Text(change.Id),
            Tenant = tenant,
            Client = change.Client!,
            Type = task.Type,
            TypeVersion = task.TypeVersion,
            Subject = task.Subject,
            SortOrder = task.Order,
            Status = (int)facts.Status,
            Version = facts.New,
            Agreed = facts.Agreed,
            WorkFinished = facts.WorkFinished,
            Stuck = facts.Stuck,
            AskerProvider = task.Asker?.Provider,
            AskerId = task.Asker?.Id,
            NotTheAsker = task.Rules.NotTheAsker,
            Title = change.Title!,
            Summary = change.Summary!,
            CreatedAt = task.CreatedAt.ToUnixTimeMilliseconds(),
            DueAt = facts.DueAt,
            NextAt = facts.NextAt,
        };
    }

    // A place somebody can take: asked by name or through a group, for themselves or for somebody who is away.
    private sealed class Place
    {
        [Column(CanBeNull = false)]
        public int Role { get; set; }

        [Column(CanBeNull = false)]
        public string Provider { get; set; } = string.Empty;

        [Column(CanBeNull = false)]
        public string Id { get; set; } = string.Empty;

        [Column(CanBeNull = false)]
        public string ForProvider { get; set; } = string.Empty;

        [Column(CanBeNull = false)]
        public string ForId { get; set; } = string.Empty;
    }

    // What changes in the row of a task.
    private sealed record Facts(TaskStatus Status, int New, bool Agreed, bool WorkFinished, bool Stuck, long? DueAt, long? NextAt)
    {
        public Facts(TaskState task, int fresh)
            : this(task.Status, fresh, task.Agreed, task.WorkFinished, task.IsStuck, task.DueAt?.ToUnixTimeMilliseconds(), task.NextAt?.ToUnixTimeMilliseconds())
        {
        }
    }

    private sealed record Change(Guid Id, TaskState? Before, IReadOnlyList<TaskEvent> All, int Known, bool HasCaller)
    {
        public TaskState After { get; } = TaskState.From(All);

        public string? Client { get; init; }

        public string? Title { get; init; }

        public string? Summary { get; init; }

        public Change With(IReadOnlyList<TaskEvent> more) => new(this.Id, this.Before, [.. this.All, .. more], this.Known, this.HasCaller);
    }
}
