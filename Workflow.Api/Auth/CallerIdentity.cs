// <copyright file="CallerIdentity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Auth;

using System.Security.Claims;
using Microsoft.AspNetCore.Http;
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
