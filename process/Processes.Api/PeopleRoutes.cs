// <copyright file="PeopleRoutes.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api;

using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Processes.Api.SignIn;
using Processes.Core;
using Processes.Store;
using Processes.Types;

internal sealed record AbsenceRequest(string Deputy, DateTimeOffset From, DateTimeOffset Until);

internal sealed record AbsenceView(string Deputy, string DeputyName, DateTimeOffset From, DateTimeOffset Until);

internal sealed record PersonRequest(string Name, string? Email = null, IReadOnlyList<string>? Groups = null);

internal sealed record PersonView(string Person, string Name, string? Email, IReadOnlyList<string> Groups, bool SwitchedOff)
{
    public static PersonView Of(KnownPerson p) => new(Names.Of(p.Seat.Person), p.Name, p.Email, [.. p.Seat.Groups.Select(Names.Of).Order(StringComparer.Ordinal)], p.SwitchedOff);
}

/// <summary>Who somebody is, who stands in for them, and what administrators do about people.</summary>
internal static class PeopleRoutes
{
    private static readonly TimeSpan InvitationLength = TimeSpan.FromDays(3);

    public static void MapPeopleRoutes(this IEndpointRouteBuilder app, SignInSettings signIn)
    {
        var me = app.MapGroup("/api/v1/me").RequireAuthorization(Access.Person).WithTags("Me");
        me.MapGet("/", (HttpContext http) =>
        {
            var actor = http.User.Actor();
            return Results.Ok(new
            {
                person = Names.Of(actor.Person),
                name = http.User.FindFirstValue(Access.NameClaim),
                verified = actor.Verified,
                isAdministrator = http.User.IsAdministrator(),
                isAuditor = http.User.HasClaim(Access.RoleClaim, Access.Auditor),
                standsInFor = actor.StandsInFor.Select(s => Names.Of(s.Person)),
            });
        });
        me.MapGet("/people", async (string search, HttpContext http, ProcessesDatabase database, CancellationToken ct)
            => search.Trim().Length < 2 ? Problems.Unusable("invalid", "search needs at least 2 characters.")
                : Results.Ok((await Store(http, database).ListAsync(20, search.Trim(), false, ct)).Select(p => new { person = Names.Of(p.Seat.Person), name = p.Name })));
        me.MapGet("/absence", async (HttpContext http, ProcessesDatabase database, CancellationToken ct) => Results.Ok(new { absence = await ShowAsync(Store(http, database), http.User.Actor().Person, ct) }));
        me.MapPut("/absence", (AbsenceRequest request, HttpContext http, ProcessesDatabase database, TimeProvider time, CancellationToken ct) => AwayAsync(http.User.Actor().Person, request, http, database, time, ct));
        me.MapDelete("/absence", (HttpContext http, ProcessesDatabase database, TimeProvider time, CancellationToken ct) => BackAsync(http.User.Actor().Person, http, database, time, ct));

        var admin = app.MapGroup("/api/v1/admin/people").RequireAuthorization(Access.Administrator).WithTags("Administration");
        admin.MapGet("/", async (string? search, HttpContext http, ProcessesDatabase database, CancellationToken ct) => Results.Ok(new { people = (await Store(http, database).ListAsync(500, search, true, ct)).Select(PersonView.Of) }));
        admin.MapGet("/log", async (HttpContext http, ProcessesDatabase database, CancellationToken ct) => Results.Ok(new { lines = await Store(http, database).LogAsync(500, ct) }));
        admin.MapPut("/{person}", SaveAsync);
        admin.MapPost("/{person}/switch-off", SwitchOffAsync);
        admin.MapPost("/{person}/switch-on", (string person, HttpContext http, ProcessesDatabase database, TimeProvider time, CancellationToken ct)
            => ForAsync(person, async who => await Store(http, database).SwitchAsync(who, false, time.GetUtcNow(), By(http), ct)));
        admin.MapDelete("/{person}", (string person, HttpContext http, ProcessesDatabase database, TimeProvider time, CancellationToken ct)
            => ForAsync(person, async who => who == http.User.Actor().Person ? null : await Store(http, database).EraseAsync(who, time.GetUtcNow(), By(http), ct)));
        admin.MapPut("/{person}/absence", (string person, AbsenceRequest request, HttpContext http, ProcessesDatabase database, TimeProvider time, CancellationToken ct)
            => Names.TryPerson(person, out var who) ? AwayAsync(who, request, http, database, time, ct) : Task.FromResult(Nobody()));
        admin.MapDelete("/{person}/absence", (string person, HttpContext http, ProcessesDatabase database, TimeProvider time, CancellationToken ct)
            => Names.TryPerson(person, out var who) ? BackAsync(who, http, database, time, ct) : Task.FromResult(Nobody()));
        if (signIn.Accounts)
        {
            admin.MapPost("/{person}/invite", async (string person, HttpContext http, SignInStore store, ProcessesDatabase database, TimeProvider time, CancellationToken ct) =>
            {
                if (!Names.TryPerson(person, out var who) || who.Provider != SignInStore.Local || !Passwords.IsName(who.Id) || await Store(http, database).FindAsync(who, ct) is not { SwitchedOff: false })
                {
                    return Problems.NotFound("There is nobody with this id who could have a password here.");
                }

                var token = await store.InviteAsync(http.User.FindFirstValue(Access.TenantClaim)!, who.Id, time.GetUtcNow(), InvitationLength, By(http), ct);
                return Results.Ok(new { link = Welcome(signIn.PublicUrl ?? new Uri($"{http.Request.Scheme}://{http.Request.Host}/"), token), until = time.GetUtcNow() + InvitationLength });
            });
        }
    }

    /// <summary>Makes the link for choosing a password.</summary>
    /// <param name="root">Where this service is.</param>
    /// <param name="token">The secret.</param>
    /// <returns>The link. What follows # isn't sent to servers, so it isn't in their logs.</returns>
    public static string Welcome(Uri root, string token) => new Uri(root, "welcome").AbsoluteUri + "#" + token;

    private static PeopleStore Store(HttpContext http, ProcessesDatabase database) => new(database, http.User.FindFirstValue(Access.TenantClaim)!);

    private static string By(HttpContext http) => Names.Of(http.User.Actor().Person);

    private static IResult Nobody() => Problems.NotFound("There is nobody with this id.");

    // null: it isn't possible for this person.
    private static async Task<IResult> ForAsync(string person, Func<PersonRef, Task<bool?>> change)
        => !Names.TryPerson(person, out var who) ? Nobody() : await change(who) switch
        {
            true => Results.NoContent(),
            false => Nobody(),
            null => Problems.Conflict("yourself", "You can't do this to yourself. Ask another administrator."),
        };

    private static async Task<AbsenceView?> ShowAsync(PeopleStore store, PersonRef person, CancellationToken ct)
        => await store.AbsenceAsync(person, ct) is { } a ? new AbsenceView(Names.Of(a.Deputy), (await store.FindAsync(a.Deputy, ct))?.Name ?? Names.Of(a.Deputy), a.From, a.Until) : null;

    private static async Task<IResult> AwayAsync(PersonRef person, AbsenceRequest request, HttpContext http, ProcessesDatabase database, TimeProvider time, CancellationToken ct)
    {
        var (store, now) = (Store(http, database), time.GetUtcNow());
        if (request.Until <= request.From || request.Until <= now || request.Until - request.From > TimeSpan.FromDays(366))
        {
            return Problems.Unusable("invalid", "until has to be later than from and than now, and at most a year later.");
        }

        if (!Names.TryPerson(request.Deputy, out var deputy) || deputy == person || await store.FindAsync(deputy, ct) is not { SwitchedOff: false })
        {
            return Problems.Unusable("invalid", "deputy has to be somebody else who is known here.");
        }

        if (await store.FindAsync(person, ct) is null)
        {
            return Nobody();
        }

        await store.SetAbsenceAsync(person, new Absence(deputy, request.From, request.Until), now, By(http), ct);
        return Results.Ok(new { absence = await ShowAsync(store, person, ct) });
    }

    private static async Task<IResult> BackAsync(PersonRef person, HttpContext http, ProcessesDatabase database, TimeProvider time, CancellationToken ct)
    {
        await Store(http, database).SetAbsenceAsync(person, null, time.GetUtcNow(), By(http), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> SaveAsync(string person, PersonRequest request, HttpContext http, SignInSettings signIn, ProcessesDatabase database, TimeProvider time, CancellationToken ct)
    {
        var groups = new List<GroupRef>();
        foreach (var text in request.Groups ?? [])
        {
            if (!Names.TryGroup(text, out var group))
            {
                return Problems.Unusable("invalid", $"\"{text}\" isn't a group. Write provider:id, such as local:data-owners.");
            }

            groups.Add(group);
        }

        if (!Names.TryPerson(person, out var who) || (who.Provider == SignInStore.Local && !Passwords.IsName(who.Id)))
        {
            return Problems.Unusable("invalid", "The id has to be a person, such as local:anna: small letters, digits and . _ @ -");
        }

        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 200 || (request.Email is not null && !MimeKit.MailboxAddress.TryParse(request.Email, out _)))
        {
            return Problems.Unusable("invalid", "A person needs a name of at most 200 characters, and email has to be an address.");
        }

        var store = Store(http, database);
        if (who == http.User.Actor().Person && http.User.IsAdministrator() && !groups.Any(signIn.Administrators.Contains) && (await store.FindAsync(who, ct))!.Seat.Groups.Any(g => signIn.Administrators.Contains(g) && !groups.Contains(g)))
        {
            return Problems.Conflict("yourself", "You would stop being an administrator. Ask another one to do this.");
        }

        return await store.SaveAsync(new KnownPerson(new Seat(who, groups), request.Name.Trim(), request.Email), time.GetUtcNow(), By(http), ct)
            ? Results.Ok(PersonView.Of((await store.FindAsync(who, ct))!))
            : Problems.Conflict("erased", "Somebody with this id was erased. Use another one: whoever gets it would also get their history.");
    }

    // Whoever left can't decide any more, so for the open tasks that name them it is looked up again who does.
    private static async Task<IResult> SwitchOffAsync(string person, HttpContext http, TypeCatalog catalog, ProcessesDatabase database, TimeProvider time, ILogger<SignInStore> logger, CancellationToken ct)
    {
        var (tenant, now) = (http.User.FindFirstValue(Access.TenantClaim)!, time.GetUtcNow());
        if (!Names.TryPerson(person, out var who))
        {
            return Nobody();
        }

        if (who == http.User.Actor().Person)
        {
            return Problems.Conflict("yourself", "You can't do this to yourself. Ask another administrator.");
        }

        if (!await Store(http, database).SwitchAsync(who, true, now, By(http), ct))
        {
            return Nobody();
        }

        var store = new TaskStore(database, tenant);
        var stillNamed = new List<Guid>();
        foreach (var id in await store.NamingAsync(who, 1000, ct))
        {
            try
            {
                await Refresher.RefreshAsync(catalog, database, tenant, (await store.ReadAsync(id, ct))!, null, RefreshReason.PersonLeft, http.User.Actor().Person, now, ct);
            }
            catch (TypeException e)
            {
                logger.LogWarning("Who decides about task {Task} couldn't be looked up again: {Why}", id, e.Message);
            }

            if ((await store.ReadAsync(id, ct))!.Task is { HasEnded: false } task && task.Who.People.Contains(who))
            {
                stillNamed.Add(id);
            }
        }

        // Their type still names this person, so somebody has to change it or hand these over.
        return Results.Ok(new { stillNamedBy = stillNamed });
    }
}
