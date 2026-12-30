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
    public static void MapPeopleRoutes(this IEndpointRouteBuilder app, SignInSettings signIn)
    {
        var me = app.MapGroup("/api/v1/me").RequireAuthorization(Access.Person).WithTags("Me");
        me.MapGet("/", (ClaimsPrincipal user) =>
        {
            var actor = user.Actor();
            return Results.Ok(new
            {
                person = Names.Of(actor.Person),
                name = user.FindFirstValue(Access.NameClaim),
                verified = actor.Verified,
                isAdministrator = user.IsAdministrator(),
                isAuditor = user.HasClaim(Access.RoleClaim, Access.Auditor),
                standsInFor = actor.StandsInFor.Select(s => Names.Of(s.Person)),
            });
        });
        me.MapGet("/people", async (string search, ClaimsPrincipal user, PeopleDesk desk, CancellationToken ct)
            => search.Trim().Length < 2 ? Problems.Unusable("invalid", "search needs at least 2 characters.")
                : Results.Ok((await desk.Store(user).ListAsync(20, search.Trim(), false, ct)).Select(p => new { person = Names.Of(p.Seat.Person), name = p.Name })));
        me.MapGet("/absence", async (ClaimsPrincipal user, PeopleDesk desk, CancellationToken ct) => Results.Ok(new { absence = await ShowAsync(desk.Store(user), user.Actor().Person, ct) }));
        me.MapPut("/absence", (AbsenceRequest request, ClaimsPrincipal user, PeopleDesk desk, CancellationToken ct) => AwayAsync(user.Actor().Person, request, user, desk, ct));
        me.MapDelete("/absence", (ClaimsPrincipal user, PeopleDesk desk, CancellationToken ct) => BackAsync(user.Actor().Person, user, desk, ct));

        var admin = app.MapGroup("/api/v1/admin/people").RequireAuthorization(Access.Administrator).WithTags("Administration");
        admin.MapGet("/", async (string? search, ClaimsPrincipal user, PeopleDesk desk, CancellationToken ct) => Results.Ok(new { people = (await desk.Store(user).ListAsync(500, search, true, ct)).Select(PersonView.Of) }));
        admin.MapGet("/log", async (ClaimsPrincipal user, PeopleDesk desk, CancellationToken ct) => Results.Ok(new { lines = await desk.Store(user).LogAsync(500, ct) }));
        admin.MapPut("/{person}", async (string person, PersonRequest request, ClaimsPrincipal user, PeopleDesk desk, CancellationToken ct)
            => await desk.SaveAsync(user, person, request, ct) switch { { Refused: { } refused } => Problems.Of(refused), var (saved, _) => Results.Ok(PersonView.Of(saved!)) });
        admin.MapPost("/{person}/switch-off", async (string person, ClaimsPrincipal user, PeopleDesk desk, CancellationToken ct)
            => Say(await desk.SwitchOffAsync(user, person, ct)));
        admin.MapPost("/{person}/switch-on", async (string person, ClaimsPrincipal user, PeopleDesk desk, CancellationToken ct) => Say(await desk.SwitchOnAsync(user, person, ct)));
        admin.MapDelete("/{person}", async (string person, ClaimsPrincipal user, PeopleDesk desk, CancellationToken ct) => Say(await desk.EraseAsync(user, person, ct)));
        admin.MapPut("/{person}/absence", (string person, AbsenceRequest request, ClaimsPrincipal user, PeopleDesk desk, CancellationToken ct)
            => Names.TryPerson(person, out var who) ? AwayAsync(who, request, user, desk, ct) : Task.FromResult(Problems.Of(Refused.Nobody)));
        admin.MapDelete("/{person}/absence", (string person, ClaimsPrincipal user, PeopleDesk desk, CancellationToken ct)
            => Names.TryPerson(person, out var who) ? BackAsync(who, user, desk, ct) : Task.FromResult(Problems.Of(Refused.Nobody)));
        if (signIn.Accounts)
        {
            admin.MapPost("/{person}/invite", async (string person, HttpContext http, PeopleDesk desk, CancellationToken ct)
                => await desk.InviteAsync(http.User, person, http.Here(), ct) switch { { Refused: { } refused } => Problems.Of(refused), var (link, until, _) => Results.Ok(new { link, until }) });
        }
    }

    /// <summary>Makes the link for choosing a password.</summary>
    /// <param name="root">Where this service is.</param>
    /// <param name="token">The secret.</param>
    /// <returns>The link. What follows # isn't sent to servers, so it isn't in their logs.</returns>
    public static string Welcome(Uri root, string token) => new Uri(root, "welcome").AbsoluteUri + "#" + token;

    /// <summary>Says how this service was reached.</summary>
    /// <param name="http">The request.</param>
    /// <returns>The address.</returns>
    public static Uri Here(this HttpContext http) => new($"{http.Request.Scheme}://{http.Request.Host}/");

    private static IResult Say((IReadOnlyList<Guid> StillNamedBy, Refused? Refused) done) => done.Refused is { } refused ? Problems.Of(refused) : Results.Ok(new { stillNamedBy = done.StillNamedBy });

    private static IResult Say(Refused? refused) => refused is null ? Results.NoContent() : Problems.Of(refused);

    private static async Task<AbsenceView?> ShowAsync(PeopleStore store, PersonRef person, CancellationToken ct)
        => await store.AbsenceAsync(person, ct) is { } a ? new AbsenceView(Names.Of(a.Deputy), (await store.FindAsync(a.Deputy, ct))?.Name ?? Names.Of(a.Deputy), a.From, a.Until) : null;

    private static async Task<IResult> AwayAsync(PersonRef person, AbsenceRequest request, ClaimsPrincipal user, PeopleDesk desk, CancellationToken ct)
        => await desk.AwayAsync(user, person, request.Deputy, request.From, request.Until, ct) is { } refused ? Problems.Of(refused) : Results.Ok(new { absence = await ShowAsync(desk.Store(user), person, ct) });

    private static async Task<IResult> BackAsync(PersonRef person, ClaimsPrincipal user, PeopleDesk desk, CancellationToken ct)
    {
        await desk.BackAsync(user, person, ct);
        return Results.NoContent();
    }
}
