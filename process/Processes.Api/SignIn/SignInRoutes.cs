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

    private const string Wrong = "This name and password don't belong together, or there were too many tries. Then wait a little.";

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
                => await store.InvitationAsync(request.Token, time.GetUtcNow(), ct) is { } invitation ? Results.Ok(new { account = invitation.Id, isFirst = invitation.Id is null }) : Problems.NotFound("This link was used, or is too old.")).RequireRateLimiting(Limit);
            open.MapPost("/invitation/accept", AcceptAsync).RequireRateLimiting(Limit);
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
            me.MapPost("/password", ChangePasswordAsync).RequireRateLimiting(Limit);
        }
    }

    /// <summary>Makes sure that somebody is sent to a page of this server. A link with another address could lead people who just signed in to a copy of this site.</summary>
    /// <param name="to">Where they want to go.</param>
    /// <returns>Where they go.</returns>
    public static string Local(string? to)
        => to is ['/', ..] && to is not ['/', '/' or '\\', ..] && !to.Any(char.IsControl) ? to : "/";

    private static IEnumerable<WayToSignIn> Ways(SignInSettings signIn)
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

    private static async Task<IResult> AcceptAsync(AcceptRequest request, HttpContext http, SignInStore store, Passwords passwords, Sessions sessions, SignInSettings signIn, TimeProvider time, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (await store.InvitationAsync(request.Token, now, ct) is not { } invitation)
        {
            return Problems.NotFound("This link was used, or is too old.");
        }

        KnownPerson? first = null;
        var account = invitation.Id ?? request.Account?.Trim().ToLowerInvariant() ?? string.Empty;
        if (invitation.Id is null)
        {
            if (!Passwords.IsName(account))
            {
                return Problems.Unusable("invalid", "account has to be a name such as anna, with small letters, digits and . _ @ -");
            }

            if (request.Email is not null && !MimeKit.MailboxAddress.TryParse(request.Email, out _))
            {
                return Problems.Unusable("invalid", "email has to be an address.");
            }

            var group = signIn.Administrators.FirstOrDefault(g => g.Provider == SignInStore.Local);
            first = new KnownPerson(new Seat(new PersonRef(SignInStore.Local, account), group is null ? [] : [group]), string.IsNullOrWhiteSpace(request.Name) ? account : request.Name.Trim(), request.Email);
        }

        if (Passwords.ProblemOf(account, request.Password) is { } problem)
        {
            return Problems.Unusable("weakPassword", problem);
        }

        return await store.AcceptAsync(request.Token, first, passwords.Hash(request.Password), now, ct) is { } person
            ? await EnterAsync(http, await sessions.StartAsync(person, SignInSettings.PasswordWay, true, ct), Wrong)
            : Problems.Conflict("notPossible", "This link was used, or there is somebody with this name.");
    }

    private static async Task<IResult> ChangePasswordAsync(NewPasswordRequest request, HttpContext http, Passwords passwords, Sessions sessions, CancellationToken ct)
    {
        var person = http.User.Actor().Person;
        if (person.Provider != SignInStore.Local || http.User.FindFirst(Access.WayClaim)?.Value != SignInSettings.PasswordWay)
        {
            return Problems.Unusable("invalid", "You don't sign in with a password here.");
        }

        if (Passwords.ProblemOf(person.Id, request.New) is { } problem)
        {
            return Problems.Unusable("weakPassword", problem);
        }

        if (await passwords.CheckAsync(person.Id, request.Old, request.New, ct) is null)
        {
            return Problems.Unusable("wrongPassword", "The old password isn't right, or there were too many tries.");
        }

        // Whoever knew the old one could still be signed in.
        await sessions.EndOthersAsync(http);
        return Results.NoContent();
    }

    private static async Task<IResult> WindowsAsync(string? returnTo, HttpContext http, Sessions sessions, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || http.User.Identity is not WindowsIdentity { IsAuthenticated: true, IsAnonymous: false, IsGuest: false, User: { } id } user)
        {
            return Problems.SignInFailed("Windows didn't say who you are.");
        }

        var groups = new List<GroupRef>();
        foreach (var group in user.Groups ?? [])
        {
            groups.Add(new GroupRef(SignInSettings.WindowsProvider, group.Value));
        }

        var person = new KnownPerson(new Seat(new PersonRef(SignInSettings.WindowsProvider, id.Value), groups), user.Name, null);
        if (await sessions.StartAsync(person, true, SignInSettings.WindowsWay, ct) is not { } session)
        {
            return Problems.SignInFailed("You can't sign in here any more. Ask an administrator.");
        }

        await http.SignInAsync(Sessions.Scheme, session);
        return Results.LocalRedirect(Local(returnTo));
    }
}
