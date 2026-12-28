// <copyright file="SystemRoutes.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api;

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Processes.Core;
using Processes.Store;
using Processes.Types;
using TaskStatus = Processes.Core.TaskStatus;

/// <summary>What systems can do: ask, look, withdraw, and publish types.</summary>
internal static class SystemRoutes
{
    /// <summary>The longest values, in characters. Files belong elsewhere, with a link here.</summary>
    public const int LongestValues = 256 * 1024;

    private const int LongestName = 200;

    public static void MapSystemRoutes(this IEndpointRouteBuilder app)
    {
        var tasks = app.MapGroup("/api/v1/tasks").RequireAuthorization(Access.System).WithTags("Tasks");
        tasks.MapPost("/", AskAsync);
        tasks.MapGet("/{id:guid}", (Guid id, HttpContext http, ProcessesDatabase database, CancellationToken ct) => OwnAsync(id, http, database, (_, task) => Task.FromResult(Results.Ok(TaskForSystem.Of(task))), ct));
        tasks.MapPost("/{id:guid}/withdraw", (Guid id, TextRequest request, HttpContext http, ProcessesDatabase database, TimeProvider time, CancellationToken ct)
            => ChangeAsync(id, http, database, (t, now) => TaskDecisions.Withdraw(t, null, Shorten(request.Text), now), time, ct));
        tasks.MapPost("/{id:guid}/finished", (Guid id, HttpContext http, ProcessesDatabase database, TimeProvider time, CancellationToken ct)
            => ChangeAsync(id, http, database, TaskDecisions.FinishWork, time, ct));
        tasks.MapPost("/{id:guid}/refresh", RefreshAsync);

        var types = app.MapGroup("/api/v1/types").WithTags("Types");
        types.MapGet("/", async (HttpContext http, ProcessesDatabase database, CancellationToken ct) => Results.Ok(await new TypeStore(database, http.AskingSystem().Tenant).ListAsync(ct))).RequireAuthorization(Access.System);
        types.MapGet("/{name}", ReadTypeAsync).RequireAuthorization(Access.System);
        types.MapPost("/check", (PublishRequest request) => Results.Ok(new { problems = TypeCatalog.Check(request.Source).Problems })).RequireAuthorization(Access.System);
        types.MapPut("/{name}", PublishAsync).RequireAuthorization(Access.Publisher);
    }

    /// <summary>Looks up again who decides, with the newest version of the type.</summary>
    /// <param name="catalog">The types.</param>
    /// <param name="tenant">Whose.</param>
    /// <param name="database">The database.</param>
    /// <param name="task">The task.</param>
    /// <param name="values">Values that say who decides; <c>null</c>: those the task was made with.</param>
    /// <param name="reason">What caused it.</param>
    /// <param name="by">Who caused it.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What came of it.</returns>
    /// <exception cref="TypeException">The newest version can't be used with these values.</exception>
    public static async Task<ChangeResult> LookUpAgainAsync(TypeCatalog catalog, string tenant, ProcessesDatabase database, StoredTask task, JsonElement? values, RefreshReason reason, PersonRef? by, DateTimeOffset now, CancellationToken ct)
    {
        var (type, version) = await catalog.CurrentAsync(tenant, task.Task.Type, ct) ?? throw new TypeException("This type isn't there any more.");
        var rules = type.RulesFor(values ?? JsonElement.Parse(task.Content));

        // Who is in a group now is only known for whoever signs in. An answer that came through a group stays, as long as groups are asked.
        bool IsStillAsked(PersonRef person) => rules.First.Who.People.Contains(person) || rules.First.Who.Groups.Count > 0;
        return await new TaskStore(database, tenant).ChangeAsync(task.Id, t => TaskDecisions.Refresh(t, rules, version, reason, by, IsStillAsked, now), now, ct);
    }

    private static string Shorten(string text) => text.Length <= TaskDecisions.LongestComment ? text : text[..TaskDecisions.LongestComment];

    private static async Task<IResult> AskAsync(AskRequest request, HttpContext http, TypeCatalog catalog, ProcessesDatabase database, Settings settings, AnswerAddresses addresses, TimeProvider time, CancellationToken ct)
    {
        var system = http.AskingSystem();
        foreach (var (name, text) in new[] { ("type", request.Type), ("key", request.Key), ("subject", request.Subject ?? "-"), ("correlationId", request.CorrelationId ?? "-") })
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > LongestName || text.Contains('\0', StringComparison.Ordinal))
            {
                return Problems.Unusable("invalid", $"{name} needs 1 to {LongestName} characters.");
            }
        }

        if (request.Values.ValueKind != JsonValueKind.Object || request.Values.GetRawText() is not { Length: <= LongestValues } values)
        {
            return Problems.Unusable("invalid", $"values has to be an object with at most {LongestValues} characters.");
        }

        PersonRef? asker = null;
        if (request.AskedBy is not null && !Names.TryPerson(request.AskedBy, out asker))
        {
            return Problems.Unusable("invalid", "askedBy has to be a person, such as local:anna.");
        }

        if (request.AnswerTo is not null && !settings.Answers.Allows(request.AnswerTo))
        {
            return Problems.Unusable("addressNotAllowed", "Answers can't be sent to this address. An administrator can allow it with Answers:Allowed.");
        }

        if (!system.MayUse(request.Type) || await catalog.CurrentAsync(system.Tenant, request.Type, ct) is not var (type, version))
        {
            return Problems.Unusable("unknownType", $"There is no type \"{request.Type}\" that this system may use.");
        }

        TaskRules rules;
        try
        {
            rules = type.RulesFor(request.Values);
        }
        catch (TypeException e)
        {
            return Problems.Unusable("invalid", e.Message);
        }

        // People come from the values too, so only now it is known whether anybody can decide.
        if (TaskRulesCheck.Check(rules).FirstOrDefault(p => !p.IsWarning) is { } wrong)
        {
            return Problems.Unusable("invalid", wrong.Text);
        }

        var page = type.Show(request.Values);
        var (now, content) = (time.GetUtcNow(), type.FingerprintOf(values));
        var task = new NewTask(Guid.CreateVersion7(now), system.Name, request.Key, request.Type, version, rules, values, content, page.Title.Length > 0 ? page.Title : type.Definition.Title, page.Summary)
        {
            Asker = asker,
            Subject = request.Subject,
            Order = request.Order,
            AnswerTo = request.AnswerTo is null ? null : addresses.Protect(request.AnswerTo),
            CorrelationId = request.CorrelationId,
        };
        var store = new TaskStore(database, system.Tenant);
        var result = await store.CreateAsync(task, now, ct);
        switch (result.Outcome)
        {
            case CreateOutcome.KeyInUse:
                return Problems.Conflict("keyInUse", "This key was used for something else.", result.Id);
            case CreateOutcome.SubjectInUse:
                return Problems.Conflict("subjectInUse", "There is one about this subject already, and there can be only one at a time.", result.Id);
            case CreateOutcome.TooLate:
                return Problems.Conflict("tooLate", "A later one about this subject was started already.", result.Id);
            case CreateOutcome.SubjectRuleMissing:
                return Problems.Unusable("subjectRuleMissing", $"The type \"{request.Type}\" doesn't say what to do with several about one subject. Add sameSubject to it.");
            case CreateOutcome.SameAsBefore:
                // It can have been made with an older version. What counts is what was kept.
                var before = (await store.ReadAsync(result.Id, ct))!;
                return Results.Ok(new AskResponse(result.Id, Texts.Status(before.Task.Status), before.Task.Content, before.Task.TypeVersion, []));
            default:
                var status = result.Outcome switch { CreateOutcome.Opened => TaskStatus.Open, CreateOutcome.Queued => TaskStatus.Queued, _ => TaskStatus.Replaced };
                return Results.Created($"/api/v1/tasks/{result.Id}", new AskResponse(result.Id, Texts.Status(status), content, version, [.. page.Problems.Select(p => p.Line == 0 ? p.Text : $"line {p.Line}: {p.Text}")]));
        }
    }

    // A system only sees its own tasks. Of others it isn't even told that they exist.
    private static async Task<IResult> OwnAsync(Guid id, HttpContext http, ProcessesDatabase database, Func<TaskStore, StoredTask, Task<IResult>> then, CancellationToken ct)
    {
        var store = new TaskStore(database, http.AskingSystem().Tenant);
        return await store.ReadAsync(id, ct) is { } task && task.Client == http.AskingSystem().Name ? await then(store, task) : Problems.NotFound();
    }

    private static Task<IResult> ChangeAsync(Guid id, HttpContext http, ProcessesDatabase database, Func<TaskState, DateTimeOffset, Result> change, TimeProvider time, CancellationToken ct)
        => OwnAsync(id, http, database, async (store, _) =>
        {
            var now = time.GetUtcNow();
            var result = await store.ChangeAsync(id, t => change(t, now), now, ct);
            return result.Refused is { } refused ? Problems.Of(refused) : Results.Ok(TaskForSystem.Of((await store.ReadAsync(id, ct))!));
        }, ct);

    private static Task<IResult> RefreshAsync(Guid id, RefreshRequest request, HttpContext http, TypeCatalog catalog, ProcessesDatabase database, TimeProvider time, CancellationToken ct)
        => OwnAsync(id, http, database, async (store, task) =>
        {
            try
            {
                var result = await LookUpAgainAsync(catalog, http.AskingSystem().Tenant, database, task, request.Values, RefreshReason.Caller, null, time.GetUtcNow(), ct);
                return result.Refused is { } refused ? Problems.Of(refused) : Results.Ok(TaskForSystem.Of((await store.ReadAsync(id, ct))!));
            }
            catch (TypeException e)
            {
                return Problems.Unusable("invalid", e.Message);
            }
        }, ct);

    private static async Task<IResult> ReadTypeAsync(string name, int? version, HttpContext http, ProcessesDatabase database, CancellationToken ct)
    {
        var types = new TypeStore(database, http.AskingSystem().Tenant);
        return (version ?? await types.CurrentAsync(name, ct)) is { } wanted && await types.ReadAsync(name, wanted, ct) is { } type
            ? Results.Ok(new TypeResponse(type.Name, type.Version, type.PublishedAt, type.PublishedBy, JsonElement.Parse(type.Definition, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }), type.Page, TypeCatalog.SourceOf(type).Parts))
            : Problems.NotFound("There is no such type.");
    }

    private static async Task<IResult> PublishAsync(string name, PublishRequest request, HttpContext http, TypeCatalog catalog, ProcessesDatabase database, TimeProvider time, CancellationToken ct)
    {
        var (system, now) = (http.AskingSystem(), time.GetUtcNow());
        var result = await catalog.PublishAsync(system.Tenant, name, request.Source, $"system:{system.Name}", now, ct);
        if (result.Version is not { } version)
        {
            return Problems.Of(result.Problems);
        }

        // Asked for again, it goes on where it stopped: tasks that have the new people already don't change.
        var changed = 0;
        if (request.UseForOpenTasks)
        {
            var store = new TaskStore(database, system.Tenant);
            foreach (var id in await store.OpenOfTypeAsync(name, ct))
            {
                try
                {
                    if (await store.ReadAsync(id, ct) is { } task && (await LookUpAgainAsync(catalog, system.Tenant, database, task, null, RefreshReason.NewVersion, null, now, ct)).Events.Count > 0)
                    {
                        changed++;
                    }
                }
                catch (TypeException)
                {
                    // The new version wants a value that this older task doesn't have. It keeps its people.
                }
            }
        }

        return Results.Ok(new PublishResponse(name, version, result.IsNew, result.Problems, changed));
    }
}
