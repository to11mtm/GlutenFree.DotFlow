// <copyright file="Sessions.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api.SignIn;

using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Processes.Core;
using Processes.Store;
using Processes.Types;

/// <summary>
/// Who is signed in. The cookie only holds a secret; who that is, their groups and whom they stand in for is asked from the database for each
/// request. So signing out, switching somebody off and taking a group away work at once.
/// </summary>
internal sealed class Sessions(SignInStore store, Settings settings, SignInSettings signIn, TimeProvider time)
{
    /// <summary>The way people are signed in: with a cookie.</summary>
    public const string Scheme = "Person";

    private const string SecretClaim = "processes/session";

    /// <summary>Keeps what a provider said about somebody, and starts a session.</summary>
    /// <param name="person">The person with the provider's groups.</param>
    /// <param name="knowsGroups">Whether the provider says anything about groups.</param>
    /// <param name="way">How they signed in.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What goes into the cookie; <c>null</c>: this person was switched off.</returns>
    public async Task<ClaimsPrincipal?> StartAsync(KnownPerson person, bool knowsGroups, string way, CancellationToken ct)
        => await new PeopleStore(store.Database, settings.Tenant).SignedInAsync(person with { Seat = person.Seat with { Groups = signIn.WithOurs(person.Seat.Groups) } }, knowsGroups, time.GetUtcNow(), ct)
            ? await this.StartAsync(person.Seat.Person, way, true, ct)
            : null;

    /// <summary>Starts a session for somebody who is known.</summary>
    /// <param name="person">The person.</param>
    /// <param name="way">How they signed in.</param>
    /// <param name="verified">Whether that proved who they are.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What goes into the cookie; <c>null</c>: this person isn't known or was switched off.</returns>
    public async Task<ClaimsPrincipal?> StartAsync(PersonRef person, string way, bool verified, CancellationToken ct)
        => await store.StartAsync(settings.Tenant, person, way, verified, time.GetUtcNow(), TimeSpan.FromHours(signIn.Hours), ct) is { } secret
            ? new ClaimsPrincipal(new ClaimsIdentity([new Claim(SecretClaim, secret)], Scheme))
            : null;

    /// <summary>Signs out.</summary>
    /// <param name="http">The request.</param>
    /// <returns>A task.</returns>
    public async Task EndAsync(HttpContext http)
    {
        if (http.User.FindFirstValue(SecretClaim) is { } secret)
        {
            await store.EndAsync(secret, http.RequestAborted);
        }

        await http.SignOutAsync(Scheme);
    }

    /// <summary>Ends all sessions of whoever asks, but this one.</summary>
    /// <param name="http">The request.</param>
    /// <returns>How many.</returns>
    public Task<int> EndOthersAsync(HttpContext http) => store.EndAllAsync(settings.Tenant, http.User.Actor().Person, http.User.FindFirstValue(SecretClaim), http.RequestAborted);

    /// <summary>Finds out who a cookie belongs to.</summary>
    /// <param name="context">The request with the cookie.</param>
    /// <returns>A task.</returns>
    public async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var secret = context.Principal?.FindFirstValue(SecretClaim);
        if (secret is null
            || await store.FindAsync(secret, time.GetUtcNow(), context.HttpContext.RequestAborted) is not { } found
            || !signIn.Knows(found.Way)
            || (found.Way == SignInSettings.NoneWay && !this.MayChoose(context.HttpContext)))
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(Scheme);
            return;
        }

        var groups = found.Person.Seat.Groups;
        List<Claim> claims =
        [
            new(SecretClaim, secret),
            new(Access.TenantClaim, found.Tenant),
            new(Access.PersonClaim, Names.Of(found.Person.Seat.Person)),
            new(Access.NameClaim, found.Person.Name),
            new(Access.WayClaim, found.Way),
            new(Access.VerifiedClaim, found.Verified ? "true" : "false"),
            .. groups.Select(g => new Claim(Access.GroupClaim, Names.Of(g))),
            .. found.StandsInFor.Select(s => new Claim(Access.StandsInClaim, JsonSerializer.Serialize(new StandsIn(Names.Of(s.Person), [.. s.Groups.Select(Names.Of)])))),
        ];
        if (groups.Any(signIn.Administrators.Contains))
        {
            claims.Add(new(Access.RoleClaim, Access.Administrator));
        }

        if (groups.Any(signIn.Auditors.Contains))
        {
            claims.Add(new(Access.RoleClaim, Access.Auditor));
        }

        context.ReplacePrincipal(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme)));
    }

    /// <summary>Says whether somebody may choose who they are: without sign-in, and from this computer unless it is allowed from elsewhere.</summary>
    /// <param name="http">The request.</param>
    /// <returns>Whether they may.</returns>
    public bool MayChoose(HttpContext http)
    {
        if (!signIn.None || signIn.NoneFromAnywhere)
        {
            return signIn.None;
        }

        // Behind a proxy on this computer, everybody comes from this computer. And a web page elsewhere can give this computer another name.
        var from = http.Connection.RemoteIpAddress;
        return (from is null || IPAddress.IsLoopback(from))
            && !http.Request.Headers.ContainsKey("X-Forwarded-For") && !http.Request.Headers.ContainsKey("Forwarded")
            && (http.Request.Host.Host is "localhost" or "[::1]" || (IPAddress.TryParse(http.Request.Host.Host, out var host) && IPAddress.IsLoopback(host)));
    }
}

/// <summary>Somebody who is away, as it is written into a claim.</summary>
/// <param name="Person">Who.</param>
/// <param name="Groups">Their groups.</param>
internal sealed record StandsIn(string Person, string[] Groups);
