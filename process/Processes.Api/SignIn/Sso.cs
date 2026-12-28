// <copyright file="Sso.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api.SignIn;

using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Processes.Core;
using Processes.Store;

/// <summary>Signs people in with OpenID Connect.</summary>
internal static class Sso
{
    public static void AddSso(this AuthenticationBuilder authentication, SsoSettings sso, Uri publicUrl) => authentication.AddOpenIdConnect(sso.Scheme, o =>
    {
        o.SignInScheme = Sessions.Scheme;
        o.Authority = sso.Authority.AbsoluteUri;
        o.RequireHttpsMetadata = sso.Authority.Scheme == "https";
        o.ClientId = sso.ClientId;
        o.ClientSecret = sso.ClientSecret;
        o.CallbackPath = sso.CallbackPath;
        o.ResponseType = OpenIdConnectResponseType.Code;
        o.UsePkce = true;

        // The answer comes as an ordinary link, so the cookies that belong to it needn't be sent from other sites.
        o.ResponseMode = OpenIdConnectResponseMode.Query;
        o.CorrelationCookie.SameSite = SameSiteMode.Lax;
        o.NonceCookie.SameSite = SameSiteMode.Lax;
        o.CorrelationCookie.SecurePolicy = o.NonceCookie.SecurePolicy = publicUrl.Scheme == "https" ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        o.MapInboundClaims = false;
        o.SaveTokens = false;
        o.GetClaimsFromUserInfoEndpoint = true;
        o.Scope.Add("email");
        foreach (var scope in sso.Scopes)
        {
            o.Scope.Add(scope);
        }

        o.ClaimActions.MapJsonKey(sso.GroupsClaim, sso.GroupsClaim);
        o.ClaimActions.MapJsonKey("email_verified", "email_verified");
        o.Events = new OpenIdConnectEvents
        {
            // Behind a proxy the request has another address than the one people see.
            OnRedirectToIdentityProvider = c =>
            {
                c.ProtocolMessage.RedirectUri = new Uri(publicUrl, sso.CallbackPath[1..]).AbsoluteUri;
                return Task.CompletedTask;
            },
            OnTicketReceived = c => ReceivedAsync(c, sso),
            OnRemoteFailure = async c =>
            {
                c.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(Sso)).LogWarning(c.Failure, "Signing in with {Provider} failed", sso.Name);
                c.HandleResponse();
                await Problems.SignInFailed("Signing in didn't work. Try again; the log of the server says why.").ExecuteAsync(c.HttpContext);
            },
        };
    });

    /// <summary>Reads who somebody is from what the server said about them.</summary>
    /// <param name="user">What it said.</param>
    /// <param name="sso">The server.</param>
    /// <returns>The person, and whether it said anything about groups; or what is wrong.</returns>
    public static (KnownPerson? Person, bool KnowsGroups, string? Problem) Read(ClaimsPrincipal user, SsoSettings sso)
    {
        if (user.FindFirstValue(sso.IdClaim) is not { Length: > 0 and < 200 } id)
        {
            return (null, false, $"The sign-in server didn't send \"{sso.IdClaim}\".");
        }

        // Entra ID sends a pointer instead of the groups when there are too many. Going on would look as if they were in none.
        if (user.FindFirst("_claim_names")?.Value.Contains($"\"{sso.GroupsClaim}\"", StringComparison.Ordinal) == true || user.HasClaim(c => c.Type == "hasgroups"))
        {
            return (null, false, "You are in too many groups for the sign-in server to send them. An administrator can limit them to those of this application.");
        }

        var groups = user.FindAll(sso.GroupsClaim).Select(c => c.Value).Where(g => g.Length is > 0 and < 200).Distinct().Select(g => new GroupRef(sso.Name, g)).ToList();
        var name = new[] { "name", "preferred_username", "email" }.Select(user.FindFirstValue).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? id;

        // An address that nobody checked could be somebody else's, and mails about tasks would go there.
        var email = string.Equals(user.FindFirstValue("email_verified"), "false", StringComparison.OrdinalIgnoreCase) ? null : user.FindFirstValue("email");
        return (new KnownPerson(new Seat(new PersonRef(sso.Name, id), groups), name.Length > 200 ? name[..200] : name, MimeKit.MailboxAddress.TryParse(email, out _) ? email : null), groups.Count > 0 || user.HasClaim(c => c.Type == sso.GroupsClaim), null);
    }

    private static async Task ReceivedAsync(TicketReceivedContext context, SsoSettings sso)
    {
        var (person, _, problem) = Read(context.Principal!, sso);
        if (person is not null && await context.HttpContext.RequestServices.GetRequiredService<Sessions>().StartAsync(person, true, sso.Name, context.HttpContext.RequestAborted) is { } session)
        {
            context.Principal = session;
            context.Properties = new AuthenticationProperties { RedirectUri = context.ReturnUri };
            return;
        }

        context.HandleResponse();
        await Problems.SignInFailed(problem ?? "You can't sign in here any more. Ask an administrator.").ExecuteAsync(context.HttpContext);
    }
}
