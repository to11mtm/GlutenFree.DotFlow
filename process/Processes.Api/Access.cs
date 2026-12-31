// <copyright file="Access.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api;

using System.Linq;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Processes.Api.SignIn;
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

    /// <summary>A person who looks after this service: people, types and what is stuck.</summary>
    public const string Administrator = "administrator";

    /// <summary>A person who may read all tasks.</summary>
    public const string Auditor = "auditor";

    /// <summary>Somebody whom Windows knows. Only to sign in.</summary>
    public const string WindowsUser = "windows-user";

    /// <summary>Chooses between a system's key and a person's cookie.</summary>
    public const string AnyScheme = "SystemOrPerson";

    /// <summary>The way systems sign in.</summary>
    public const string SystemScheme = "SystemKey";

    /// <summary>What a sign-in says about somebody. Every way to sign in has to fill these.</summary>
    public const string TenantClaim = "processes/tenant";
    public const string PersonClaim = "processes/person";
    public const string GroupClaim = "processes/group";
    public const string VerifiedClaim = "processes/verified";
    public const string NameClaim = "processes/name";
    public const string WayClaim = "processes/way";
    public const string RoleClaim = "processes/role";
    public const string StandsInClaim = "processes/stands-in-for";
    public const string SystemClaim = "processes/system";
    public const string PublisherClaim = "processes/may-publish";

    /// <summary>Gets the person who acts, with their groups.</summary>
    /// <param name="user">Who signed in.</param>
    /// <returns>The person.</returns>
    public static Actor Actor(this ClaimsPrincipal user)
    {
        var person = Names.TryPerson(user.FindFirstValue(PersonClaim), out var p) ? p : throw new InvalidOperationException("Nobody signed in. The route needs the rule for people.");
        var groups = user.FindAll(GroupClaim).Select(c => Names.TryGroup(c.Value, out var g) ? g : null).OfType<GroupRef>().Distinct().ToList();
        var away = user.FindAll(StandsInClaim).Select(c => JsonSerializer.Deserialize<StandsIn>(c.Value)!)
            .Select(s => new Seat(Names.TryPerson(s.Person, out var who) ? who : throw new InvalidOperationException("Not a person."), [.. s.Groups.Select(g => Names.TryGroup(g, out var group) ? group : null).OfType<GroupRef>()]));
        return new Actor(new Seat(person, groups), [.. away], user.HasClaim(VerifiedClaim, "true"));
    }

    /// <summary>Says whether somebody is an administrator.</summary>
    /// <param name="user">Who signed in.</param>
    /// <returns>Whether they are.</returns>
    public static bool IsAdministrator(this ClaimsPrincipal user) => user.HasClaim(RoleClaim, Administrator);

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
