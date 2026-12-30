// <copyright file="SignInRoutes.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api.SignIn;

using System.Collections.Generic;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Processes.Core;
using Processes.Store;
using Processes.Types;

internal sealed record ChooseRequest(string Person);

internal sealed record PasswordRequest(string Name, string Password);

internal sealed record InvitationRequest(string Token);

internal sealed record AcceptRequest(string Token, string Password, string? Account = null, string? Name = null, string? Email = null);

internal sealed record NewPasswordRequest(string Old, string New);

internal sealed record WayToSignIn(string Kind, string Text, string Path);

/// <summary>Signing in and out. These routes are open: whoever uses them isn't signed in yet.</summary>
internal static class SignInRoutes
{
    /// <summary>The limit for everything where somebody could guess.</summary>
    public const string Limit = "sign-in";

    /// <summary>What is said about a wrong name or password.</summary>
    public const string Wrong = "This name and password don't belong together, or there were too many tries. Then wait a little.";

    public static void MapSignInRoutes(this IEndpointRouteBuilder app, SignInSettings signIn)
    {
        var open = app.MapGroup("/api/v1/sign-in").AllowAnonymous().WithTags("Sign-in");
        open.MapGet("/", async (HttpContext http, Sessions sessions, Settings settings, ProcessesDatabase database, CancellationToken ct) => Results.Ok(new
        {
            ways = Ways(signIn),
            people = sessions.MayChoose(http) ? (await new PeopleStore(database, settings.Tenant).ListAsync(200, null, false, ct)).Select(p => new { person = Names.Of(p.Seat.Person), name = p.Name }) : null,
        }));
        if (signIn.None)
        {
            open.MapPost("/none", async (ChooseRequest request, HttpContext http, Sessions sessions, CancellationToken ct)
                => !sessions.MayChoose(http) ? Problems.SignInFailed("Without sign-in this only works on the server itself. See SignIn:None:AllowRemote.")
                    : await EnterAsync(http, Names.TryPerson(request.Person, out var person) ? await sessions.StartAsync(person, SignInSettings.NoneWay, false, ct) : null, "There is nobody with this id."));
        }

        if (signIn.Accounts)
        {
            open.MapPost("/password", async (PasswordRequest request, HttpContext http, Passwords passwords, Sessions sessions, CancellationToken ct)
                => await EnterAsync(http, await passwords.CheckAsync(request.Name, request.Password, null, ct) is { } person ? await sessions.StartAsync(person, SignInSettings.PasswordWay, true, ct) : null, Wrong)).RequireRateLimiting(Limit);
            open.MapPost("/invitation", async (InvitationRequest request, SignInStore store, TimeProvider time, CancellationToken ct)
                => await store.InvitationAsync(request.Token, time.GetUtcNow(), ct) is { } invitation ? Results.Ok(new { account = invitation.Id, isFirst = invitation.Id is null }) : Problems.Of(Passwords.UsedLink)).RequireRateLimiting(Limit);
            open.MapPost("/invitation/accept", async (AcceptRequest request, HttpContext http, Passwords passwords, Sessions sessions, CancellationToken ct)
                => await passwords.AcceptAsync(request, ct) switch { { Refused: { } refused } => Problems.Of(refused), var (person, _) => await EnterAsync(http, await sessions.StartAsync(person!, SignInSettings.PasswordWay, true, ct), Wrong) }).RequireRateLimiting(Limit);
        }

        foreach (var sso in signIn.Sso)
        {
            open.MapGet("/sso/" + sso.Name, (string? returnTo) => Results.Challenge(new AuthenticationProperties { RedirectUri = Local(returnTo) }, [sso.Scheme]));
        }

        if (signIn.Windows)
        {
            app.MapGet("/api/v1/sign-in/windows", WindowsAsync).RequireAuthorization(Access.WindowsUser).WithTags("Sign-in");
        }

        var me = app.MapGroup("/api/v1/me").RequireAuthorization(Access.Person).WithTags("Me");
        me.MapPost("/sign-out", async (HttpContext http, Sessions sessions) =>
        {
            await sessions.EndAsync(http);
            return Results.NoContent();
        });
        me.MapPost("/sign-out-elsewhere", async (HttpContext http, Sessions sessions) => Results.Ok(new { ended = await sessions.EndOthersAsync(http) }));
        if (signIn.Accounts)
        {
            me.MapPost("/password", async (NewPasswordRequest request, HttpContext http, Passwords passwords, CancellationToken ct)
                => await passwords.ChangeAsync(http, request.Old, request.New, ct) is { } refused ? Problems.Of(refused) : Results.NoContent()).RequireRateLimiting(Limit);
        }
    }

    /// <summary>Makes sure that somebody is sent to a page of this server. A link with another address could lead people who just signed in to a copy of this site.</summary>
    /// <param name="to">Where they want to go.</param>
    /// <returns>Where they go.</returns>
    public static string Local(string? to)
        => to is ['/', ..] && to is not ['/', '/' or '\\', ..] && !to.Any(char.IsControl) ? to : "/";

    /// <summary>Says how people can sign in.</summary>
    /// <param name="signIn">The settings.</param>
    /// <returns>The ways.</returns>
    public static IEnumerable<WayToSignIn> Ways(SignInSettings signIn)
    {
        const string Root = "/api/v1/sign-in/";
        if (signIn.None)
        {
            yield return new("none", "Choose who you are", Root + "none");
        }

        foreach (var sso in signIn.Sso)
        {
            yield return new("sso", sso.Text, Root + "sso/" + sso.Name);
        }

        if (signIn.Windows)
        {
            yield return new("windows", "Windows", Root + "windows");
        }

        if (signIn.Accounts)
        {
            yield return new("password", "Name and password", Root + "password");
        }
    }

    private static async Task<IResult> EnterAsync(HttpContext http, System.Security.Claims.ClaimsPrincipal? session, string wrong)
    {
        if (session is null)
        {
            return Problems.SignInFailed(wrong);
        }

        await http.SignInAsync(Sessions.Scheme, session);
        return Results.NoContent();
    }

    private static async Task<IResult> WindowsAsync(string? returnTo, HttpContext http, Sessions sessions, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || http.User.Identity is not WindowsIdentity { IsAuthenticated: true, IsAnonymous: false, IsGuest: false, User: { } id } user)
        {
            return Results.LocalRedirect(SignInProblems.Page(SignInProblems.Failed));
        }

        var groups = new List<GroupRef>();
        foreach (var group in user.Groups ?? [])
        {
            groups.Add(new GroupRef(SignInSettings.WindowsProvider, group.Value));
        }

        var person = new KnownPerson(new Seat(new PersonRef(SignInSettings.WindowsProvider, id.Value), groups), user.Name, null);
        if (await sessions.StartAsync(person, true, SignInSettings.WindowsWay, ct) is not { } session)
        {
            return Results.LocalRedirect(SignInProblems.Page(SignInProblems.Off));
        }

        await http.SignInAsync(Sessions.Scheme, session);
        return Results.LocalRedirect(Local(returnTo));
    }
}
