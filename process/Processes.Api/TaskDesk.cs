// <copyright file="TaskDesk.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api;

using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Processes.Core;
using Processes.Store;
using Processes.Types;
using TaskStatus = Processes.Core.TaskStatus;

/// <summary>What came of something somebody did with a task.</summary>
/// <param name="Task">The task as it is now.</param>
/// <param name="Refused">Why nothing happened. Without this and without a task: there is none that they may know about.</param>
internal sealed record Done(TaskForPerson? Task, Refusal? Refused = null);

/// <summary>What people do with tasks, and what they may see. The API and the pages both go through here, so that they can't differ.</summary>
internal sealed class TaskDesk(TypeCatalog catalog, ProcessesDatabase database, TimeProvider time)
{
    /// <summary>Gets the tasks where somebody signed in.</summary>
    /// <param name="user">Who.</param>
    /// <returns>The store.</returns>
    public TaskStore Tasks(ClaimsPrincipal user) => new(database, user.FindFirstValue(Access.TenantClaim)!);

    /// <summary>Gets the people where somebody signed in.</summary>
    /// <param name="user">Who.</param>
    /// <returns>The store.</returns>
    public PeopleStore People(ClaimsPrincipal user) => new(database, user.FindFirstValue(Access.TenantClaim)!);

    /// <summary>Finds a task, for those who are asked, who asked, and who had a part in it; administrators and auditors. Others aren't told that there is such a task.</summary>
    /// <param name="user">Who asks.</param>
    /// <param name="id">The task.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What is known about it.</returns>
    public async Task<StoredTask?> FindAsync(ClaimsPrincipal user, Guid id, CancellationToken ct)
    {
        if (await this.Tasks(user).ReadAsync(id, ct) is not { } task)
        {
            return null;
        }

        if (user.HasClaim(c => c.Type == Access.RoleClaim))
        {
            return task;
        }

        var actor = user.Actor();
        var seats = actor.StandsInFor.Prepend(actor.Self).ToList();
        return task.Task.Asker == actor.Person
            || (task.Task.Status != TaskStatus.Queued && seats.Exists(task.Task.Who.Includes))
            || task.Task.Answers.Any(a => a.By == actor.Person || a.For == actor.Person)
                ? task
                : null;
    }

    /// <summary>Shows a task to somebody.</summary>
    /// <param name="user">Who.</param>
    /// <param name="task">The task.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What they see, and what they can answer.</returns>
    public async Task<TaskForPerson> ShowAsync(ClaimsPrincipal user, StoredTask task, CancellationToken ct)
    {
        var (state, values, now) = (task.Task, JsonElement.Parse(task.Content), time.GetUtcNow());
        var type = (await catalog.GetAsync(user.FindFirstValue(Access.TenantClaim)!, state.Type, state.TypeVersion, ct))!;
        var page = type.Show(values);

        // The rules say what can be answered, by trying it. The page never has to guess.
        var tried = type.Buttons(values).Select(b => (Button: b, Result: TaskDecisions.Answer(state, user.Actor(), b.Key, "-", now))).ToList();
        var agreed = state.Counting.Where(a => state.Rules.Outcomes.Any(o => o.Key == a.Outcome && o.Agrees)).GroupBy(a => a.Outcome).Select(g => g.Count()).DefaultIfEmpty(0).Max();
        return new TaskForPerson(
            task.Id,
            state.Type,
            type.Definition.Title,
            task.Title,
            Texts.Status(state.Status),
            state.Asker is null ? null : Names.Of(state.Asker),
            state.CreatedAt,
            state.DueAt,
            state.Outcome,
            state.Need,
            agreed,
            PageBlock.Of(page.Blocks),
            page.Problems.Count > 0 ? values : null,
            state.Content,
            [.. tried.Where(t => t.Result is { Refused: null, Events.Count: > 0 }).Select(t => t.Button)],
            tried.Select(t => t.Result.Refused?.Text).FirstOrDefault(t => t is not null),
            [.. task.Events.Select(HistoryLine.Of)]);
    }

    /// <summary>Says what the answers of a task are called.</summary>
    /// <param name="user">Who asks.</param>
    /// <param name="task">The task.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The texts, by key.</returns>
    public async Task<Dictionary<string, string>> AnswersAsync(ClaimsPrincipal user, StoredTask task, CancellationToken ct)
        => (await catalog.GetAsync(user.FindFirstValue(Access.TenantClaim)!, task.Task.Type, task.Task.TypeVersion, ct))!.Buttons(JsonElement.Parse(task.Content)).ToDictionary(b => b.Key, b => b.Text);

    /// <summary>Says for whom somebody can answer: for themselves, or for those they stand in for.</summary>
    /// <param name="user">Who.</param>
    /// <param name="task">The task.</param>
    /// <returns>The people.</returns>
    public IReadOnlyList<PersonRef> Places(ClaimsPrincipal user, StoredTask task)
    {
        var (actor, now) = (user.Actor(), time.GetUtcNow());
        return [.. actor.StandsInFor.Prepend(actor.Self).Select(s => s.Person)
            .Where(p => task.Task.Rules.Outcomes.Any(o => TaskDecisions.Answer(task.Task, actor, o.Key, "-", now, p) is { Refused: null, Events.Count: > 0 }))];
    }

    /// <summary>Answers.</summary>
    /// <param name="user">Who.</param>
    /// <param name="id">The task.</param>
    /// <param name="request">The answer, and what they saw.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What came of it.</returns>
    public async Task<Done> AnswerAsync(ClaimsPrincipal user, Guid id, AnswerRequest request, CancellationToken ct)
    {
        PersonRef? onBehalfOf = null;
        return request.OnBehalfOf is not null && !Names.TryPerson(request.OnBehalfOf, out onBehalfOf)
            ? new Done(null, new Refusal(RefusalKind.Invalid, "onBehalfOf has to be a person, such as local:anna."))
            : await this.ChangeAsync(
                user,
                id,
                (t, a, now) => t.Content == request.Content
                    ? TaskDecisions.Answer(t, a, request.Outcome, request.Comment, now, onBehalfOf)
                    : new Result([], new Refusal(RefusalKind.Invalid, "This isn't what the task shows. Load it again before you decide.")),
                ct);
    }

    /// <summary>Says something about a task.</summary>
    /// <param name="user">Who.</param>
    /// <param name="id">The task.</param>
    /// <param name="text">What.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What came of it.</returns>
    public Task<Done> CommentAsync(ClaimsPrincipal user, Guid id, string text, CancellationToken ct) => this.ChangeAsync(user, id, (t, a, now) => TaskDecisions.Comment(t, a.Person, text, now), ct);

    /// <summary>Gives a place to somebody else.</summary>
    /// <param name="user">Who.</param>
    /// <param name="id">The task.</param>
    /// <param name="to">Who gets it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What came of it.</returns>
    public async Task<Done> HandOverAsync(ClaimsPrincipal user, Guid id, string to, CancellationToken ct)
    {
        if (!Names.TryPerson(to, out var person))
        {
            return new Done(null, new Refusal(RefusalKind.Invalid, "to has to be a person, such as local:tom."));
        }

        // With their groups: the rules refuse somebody who is asked already. Somebody who isn't known yet can still sign in later.
        var known = await this.People(user).FindAsync(person, ct);
        return known is { SwitchedOff: true }
            ? new Done(null, new Refusal(RefusalKind.Invalid, "This person can't sign in any more."))
            : await this.ChangeAsync(user, id, (t, a, now) => TaskDecisions.HandOver(t, a, known?.Seat ?? new Seat(person, []), now), ct);
    }

    /// <summary>Looks up again who decides. Whoever asked waits for it, and is the one who notices that the wrong people are asked.</summary>
    /// <param name="user">Who.</param>
    /// <param name="id">The task.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What came of it.</returns>
    public async Task<Done> RefreshAsync(ClaimsPrincipal user, Guid id, CancellationToken ct)
    {
        if (await this.FindAsync(user, id, ct) is not { } task)
        {
            return new Done(null);
        }

        if (!MayRefresh(user, task))
        {
            return new Done(null, new Refusal(RefusalKind.NotAsked, "Only whoever asked, or an administrator, can look up again who decides."));
        }

        try
        {
            var result = await Refresher.RefreshAsync(catalog, database, user.FindFirstValue(Access.TenantClaim)!, task, null, RefreshReason.Person, user.Actor().Person, time.GetUtcNow(), ct);
            return result.Refused is { } refused ? new Done(null, refused) : new Done(await this.ShowAsync(user, (await this.Tasks(user).ReadAsync(id, ct))!, ct));
        }
        catch (TypeException e)
        {
            return new Done(null, new Refusal(RefusalKind.Invalid, e.Message));
        }
    }

    /// <summary>Says whether somebody may look up again who decides.</summary>
    /// <param name="user">Who.</param>
    /// <param name="task">The task.</param>
    /// <returns>Whether they may.</returns>
    public static bool MayRefresh(ClaimsPrincipal user, StoredTask task) => task.Task.Asker == user.Actor().Person || user.IsAdministrator();

    private async Task<Done> ChangeAsync(ClaimsPrincipal user, Guid id, Func<TaskState, Actor, DateTimeOffset, Result> change, CancellationToken ct)
    {
        if (await this.FindAsync(user, id, ct) is null)
        {
            return new Done(null);
        }

        var (store, actor, now) = (this.Tasks(user), user.Actor(), time.GetUtcNow());
        var result = await store.ChangeAsync(id, t => change(t, actor, now), now, ct);
        return result.Refused is { } refused ? new Done(null, refused) : new Done(await this.ShowAsync(user, (await store.ReadAsync(id, ct))!, ct));
    }
}
