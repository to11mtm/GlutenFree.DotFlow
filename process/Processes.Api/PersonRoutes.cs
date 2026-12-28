// <copyright file="PersonRoutes.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api;

using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Processes.Core;
using Processes.Store;
using TaskStatus = Processes.Core.TaskStatus;

/// <summary>What people can do: see what waits for them, decide, comment, and hand over.</summary>
internal static class PersonRoutes
{
    public static void MapPersonRoutes(this IEndpointRouteBuilder app)
    {
        var me = app.MapGroup("/api/v1/me").RequireAuthorization(Access.Person).WithTags("Me");
        me.MapGet("/inbox", (string? after, int? limit, HttpContext http, ProcessesDatabase database, CancellationToken ct)
            => ListAsync(http, database, s => s.InboxAsync(http.User.Actor(), limit ?? 50, after, ct)));
        me.MapGet("/inbox/count", async (HttpContext http, ProcessesDatabase database, CancellationToken ct) => Results.Ok(new { count = await Store(http, database).InboxCountAsync(http.User.Actor(), ct) }));
        me.MapGet("/asked", (string? after, int? limit, HttpContext http, ProcessesDatabase database, CancellationToken ct)
            => ListAsync(http, database, s => s.AskedByAsync(http.User.Actor().Person, limit ?? 50, after, ct)));
        me.MapGet("/answered", (string? after, int? limit, HttpContext http, ProcessesDatabase database, CancellationToken ct)
            => ListAsync(http, database, s => s.AnsweredByAsync(http.User.Actor().Person, limit ?? 50, after, ct)));

        me.MapGet("/tasks/{id:guid}", async (Guid id, HttpContext http, TypeCatalog catalog, ProcessesDatabase database, TimeProvider time, CancellationToken ct)
            => await VisibleAsync(id, http, database, ct) is { } task ? Results.Ok(await ShowAsync(task, http, catalog, time.GetUtcNow(), ct)) : Problems.NotFound());
        me.MapPost("/tasks/{id:guid}/answer", AnswerAsync);
        me.MapPost("/tasks/{id:guid}/comments", (Guid id, TextRequest request, HttpContext http, TypeCatalog catalog, ProcessesDatabase database, TimeProvider time, CancellationToken ct)
            => ChangeAsync(id, http, catalog, database, time, (t, a, now) => TaskDecisions.Comment(t, a.Person, request.Text, now), ct));
        me.MapPost("/tasks/{id:guid}/hand-over", (Guid id, HandOverRequest request, HttpContext http, TypeCatalog catalog, ProcessesDatabase database, TimeProvider time, CancellationToken ct)
            => HandOverAsync(id, request, http, catalog, database, time, ct));
        me.MapPost("/tasks/{id:guid}/refresh", RefreshAsync);
    }

    private static TaskStore Store(HttpContext http, ProcessesDatabase database) => new(database, http.User.FindFirstValue(Access.TenantClaim)!);

    private static async Task<IResult> ListAsync(HttpContext http, ProcessesDatabase database, Func<TaskStore, Task<TaskPage>> list)
    {
        try
        {
            return Results.Ok(TaskList.Of(await list(Store(http, database))));
        }
        catch (ArgumentException e) when (e.ParamName == "after")
        {
            return Problems.Unusable("invalid", "after has to be the \"next\" of an earlier answer.");
        }
    }

    // Those who are asked, who asked, and who had a part in it; administrators and auditors. Others aren't told that there is such a task.
    private static async Task<StoredTask?> VisibleAsync(Guid id, HttpContext http, ProcessesDatabase database, CancellationToken ct)
    {
        if (await Store(http, database).ReadAsync(id, ct) is not { } task)
        {
            return null;
        }

        if (http.User.HasClaim(c => c.Type == Access.RoleClaim))
        {
            return task;
        }

        var actor = http.User.Actor();
        var seats = actor.StandsInFor.Prepend(actor.Self).ToList();
        return task.Task.Asker == actor.Person
            || (task.Task.Status != TaskStatus.Queued && seats.Exists(task.Task.Who.Includes))
            || task.Task.Answers.Any(a => a.By == actor.Person || a.For == actor.Person)
                ? task
                : null;
    }

    private static async Task<TaskForPerson> ShowAsync(StoredTask task, HttpContext http, TypeCatalog catalog, DateTimeOffset now, CancellationToken ct)
    {
        var (state, values) = (task.Task, JsonElement.Parse(task.Content));
        var type = (await catalog.GetAsync(http.User.FindFirstValue(Access.TenantClaim)!, state.Type, state.TypeVersion, ct))!;
        var page = type.Show(values);

        // The rules say what can be answered, by trying it. The page never has to guess.
        var tried = type.Buttons(values).Select(b => (Button: b, Result: TaskDecisions.Answer(state, http.User.Actor(), b.Key, "-", now))).ToList();
        var agreed = state.Counting.Where(a => state.Rules.Outcomes.Any(o => o.Key == a.Outcome && o.Agrees)).GroupBy(a => a.Outcome).Select(g => g.Count()).DefaultIfEmpty(0).Max();
        return new TaskForPerson(
            task.Id,
            state.Type,
            type.Definition.Title,
            task.Title,
            Texts.Status(state.Status),
            state.Asker is null ? null : Types.Names.Of(state.Asker),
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

    private static async Task<IResult> AnswerAsync(Guid id, AnswerRequest request, HttpContext http, TypeCatalog catalog, ProcessesDatabase database, TimeProvider time, CancellationToken ct)
    {
        PersonRef? onBehalfOf = null;
        if (request.OnBehalfOf is not null && !Types.Names.TryPerson(request.OnBehalfOf, out onBehalfOf))
        {
            return Problems.Unusable("invalid", "onBehalfOf has to be a person, such as local:anna.");
        }

        return await ChangeAsync(
            id,
            http,
            catalog,
            database,
            time,
            (t, a, now) => t.Content == request.Content
                ? TaskDecisions.Answer(t, a, request.Outcome, request.Comment, now, onBehalfOf)
                : new Result([], new Refusal(RefusalKind.Invalid, "This isn't what the task shows. Load it again before you decide.")),
            ct);
    }

    private static async Task<IResult> HandOverAsync(Guid id, HandOverRequest request, HttpContext http, TypeCatalog catalog, ProcessesDatabase database, TimeProvider time, CancellationToken ct)
    {
        if (!Types.Names.TryPerson(request.To, out var to))
        {
            return Problems.Unusable("invalid", "to has to be a person, such as local:tom.");
        }

        // With their groups: the rules refuse somebody who is asked already. Somebody who isn't known yet can still sign in later.
        var known = await new PeopleStore(database, http.User.FindFirstValue(Access.TenantClaim)!).FindAsync(to, ct);
        return known is { SwitchedOff: true }
            ? Problems.Unusable("invalid", "This person can't sign in any more.")
            : await ChangeAsync(id, http, catalog, database, time, (t, a, now) => TaskDecisions.HandOver(t, a, known?.Seat ?? new Seat(to, []), now), ct);
    }

    private static async Task<IResult> ChangeAsync(Guid id, HttpContext http, TypeCatalog catalog, ProcessesDatabase database, TimeProvider time, Func<TaskState, Actor, DateTimeOffset, Result> change, CancellationToken ct)
    {
        if (await VisibleAsync(id, http, database, ct) is null)
        {
            return Problems.NotFound();
        }

        var (store, actor, now) = (Store(http, database), http.User.Actor(), time.GetUtcNow());
        var result = await store.ChangeAsync(id, t => change(t, actor, now), now, ct);
        return result.Refused is { } refused ? Problems.Of(refused) : Results.Ok(await ShowAsync((await store.ReadAsync(id, ct))!, http, catalog, now, ct));
    }

    // Whoever asked waits for it, and is the one who notices that the wrong people are asked.
    private static async Task<IResult> RefreshAsync(Guid id, HttpContext http, TypeCatalog catalog, ProcessesDatabase database, TimeProvider time, CancellationToken ct)
    {
        var (person, now) = (http.User.Actor().Person, time.GetUtcNow());
        if (await VisibleAsync(id, http, database, ct) is not { } task)
        {
            return Problems.NotFound();
        }

        if (task.Task.Asker != person && !http.User.IsAdministrator())
        {
            return Problems.Of(new Refusal(RefusalKind.NotAsked, "Only whoever asked, or an administrator, can look up again who decides."));
        }

        try
        {
            var result = await Refresher.RefreshAsync(catalog, database, http.User.FindFirstValue(Access.TenantClaim)!, task, null, RefreshReason.Person, person, now, ct);
            return result.Refused is { } refused ? Problems.Of(refused) : Results.Ok(await ShowAsync((await Store(http, database).ReadAsync(id, ct))!, http, catalog, now, ct));
        }
        catch (Types.TypeException e)
        {
            return Problems.Unusable("invalid", e.Message);
        }
    }
}
