// <copyright file="Access.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api;

using System.Linq;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Processes.Core;
using Processes.Store;
using Processes.Types;

/// <summary>Who may use what. Each route has one of these rules; a test makes sure of it.</summary>
internal static class Access
{
    /// <summary>A system with a key.</summary>
    public const string System = "system";

    /// <summary>A system that may publish task types.</summary>
    public const string Publisher = "publisher";

    /// <summary>A person.</summary>
    public const string Person = "person";

    /// <summary>The way systems sign in.</summary>
    public const string SystemScheme = "SystemKey";

    /// <summary>What a sign-in says about somebody. Every way to sign in has to fill these.</summary>
    public const string TenantClaim = "processes/tenant";
    public const string PersonClaim = "processes/person";
    public const string GroupClaim = "processes/group";
    public const string VerifiedClaim = "processes/verified";
    public const string SystemClaim = "processes/system";
    public const string PublisherClaim = "processes/may-publish";

    /// <summary>Gets the person who acts, with their groups.</summary>
    /// <param name="user">Who signed in.</param>
    /// <returns>The person.</returns>
    public static Actor Actor(this ClaimsPrincipal user)
    {
        var person = Names.TryPerson(user.FindFirstValue(PersonClaim), out var p) ? p : throw new InvalidOperationException("Nobody signed in. The route needs the rule for people.");
        var groups = user.FindAll(GroupClaim).Select(c => Names.TryGroup(c.Value, out var g) ? g : null).OfType<GroupRef>().Distinct().ToList();

        // Those who are away and named this person come with the sign-in, step S6.
        return new Actor(new Seat(person, groups), [], user.HasClaim(VerifiedClaim, "true"));
    }

    /// <summary>Gets the system that asks.</summary>
    /// <param name="http">The request.</param>
    /// <returns>The system.</returns>
    public static KnownSystem AskingSystem(this HttpContext http) => (KnownSystem)http.Items[typeof(KnownSystem)]!;
}

/// <summary>Lets systems in with <c>Authorization: Bearer prk_…</c>.</summary>
internal sealed class SystemKeyHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, SystemStore systems)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        const string Start = "Bearer ";
        var header = this.Request.Headers.Authorization.ToString();
        if (!header.StartsWith(Start + SystemStore.KeyPrefix, StringComparison.Ordinal))
        {
            return AuthenticateResult.NoResult();
        }

        if (await systems.FindAsync(header[Start.Length..].Trim(), this.Context.RequestAborted) is not { } system)
        {
            return AuthenticateResult.Fail("This key isn't known, or was switched off.");
        }

        this.Context.Items[typeof(KnownSystem)] = system;
        var identity = new ClaimsIdentity([new Claim(Access.SystemClaim, system.Name), new Claim(Access.TenantClaim, system.Tenant)], this.Scheme.Name);
        if (system.MayPublish)
        {
            identity.AddClaim(new Claim(Access.PublisherClaim, "true"));
        }

        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), this.Scheme.Name));
    }
}
