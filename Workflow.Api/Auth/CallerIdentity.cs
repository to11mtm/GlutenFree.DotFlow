// <copyright file="CallerIdentity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Auth;

using System.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>
/// 🪪 Resolves the caller identity for audit fields (Phase 2.7.0 — extracted from Program.cs)~ ✨.
/// </summary>
/// <remarks>
/// Resolution order: an explicit <c>X-Caller-Id</c> header override → the authenticated principal's
/// <see cref="ClaimTypes.NameIdentifier"/>/<c>sub</c>/name claim → the <c>"system"</c> fallback.
/// Once auth (2.7.7) lands the claim path becomes the primary source~ 🌸.
/// </remarks>
public static class CallerIdentity
{
    /// <summary>The fallback caller id used when nothing else resolves~ 🤖.</summary>
    public const string SystemCaller = "system";

    /// <summary>The header a caller can put its own reference in, for the audit log.</summary>
    public const string CorrelationIdHeader = "X-Correlation-Id";

    private const int MaxCorrelationIdLength = 200;

    /// <summary>
    /// Resolves the caller id for the current request~ 🪪.
    /// </summary>
    /// <param name="context">The HTTP context.</param>
    /// <returns>The resolved caller id (never <c>null</c>).</returns>
    public static string ResolveCallerId(this HttpContext context) => Resolve(context).Id;

    /// <summary>Resolves who makes the change in this request, for the audit log.</summary>
    /// <param name="context">The HTTP context.</param>
    /// <returns>The caller, whether it signed in, and its correlation id (cut to 200 characters).</returns>
    public static ChangeContext ResolveChange(this HttpContext context)
    {
        var (id, verified) = Resolve(context);
        var correlationId = context.Request.Headers[CorrelationIdHeader].ToString().Trim();
        return new ChangeContext(
            id,
            verified,
            correlationId.Length == 0 ? null : correlationId[..Math.Min(correlationId.Length, MaxCorrelationIdLength)]);
    }

    /// <summary>Resolves who answers a wait in this request.</summary>
    /// <param name="context">The HTTP context.</param>
    /// <param name="onBehalfOf">For whom the caller answers.</param>
    /// <returns>The caller with its roles, or what it claims to be if this server asks nobody to sign in.</returns>
    public static Answerer ResolveAnswerer(this HttpContext context, string? onBehalfOf = null)
    {
        var (id, verified) = Resolve(context);
        if (!context.RequestServices.GetRequiredService<IOptionsMonitor<ApiAuthOptions>>().CurrentValue.Require)
        {
            return Answerer.WithoutSignIn(id, onBehalfOf);
        }

        // A sign-in without an id must not get one from a header.
        var roles = context.User.Identities.SelectMany(i => i.FindAll(i.RoleClaimType)).Select(c => c.Value);
        return Answerer.SignedIn(verified ? id : null, roles, onBehalfOf);
    }

    private static (string Id, bool Verified) Resolve(HttpContext context)
    {
        // Authenticated principal wins (2.7.7) — the key/token identity is authoritative~
        var user = context.User;
        if (user?.Identity?.IsAuthenticated == true)
        {
            var claim = user.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? user.FindFirst("sub")?.Value
                ?? user.Identity?.Name;

            if (!string.IsNullOrWhiteSpace(claim))
            {
                return (claim, true);
            }
        }

        // Unauthenticated/dev: honour an explicit X-Caller-Id override~
        if (context.Request.Headers.TryGetValue("X-Caller-Id", out var headerValue)
            && !string.IsNullOrWhiteSpace(headerValue))
        {
            return (headerValue.ToString(), false);
        }

        return (SystemCaller, false);
    }
}
