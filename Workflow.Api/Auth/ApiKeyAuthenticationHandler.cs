// <copyright file="ApiKeyAuthenticationHandler.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Auth;

using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>
/// 🔑 Phase 2.7.7 — Options for the API-key authentication scheme (no state — keys are read from the
/// live <see cref="ApiAuthOptions"/>)~ ✨.
/// </summary>
public sealed class ApiKeyOptions : AuthenticationSchemeOptions
{
}

/// <summary>
/// 🔑 Phase 2.7.7 — Validates the <c>X-API-Key</c> header against the configured, hashed keys and
/// builds a <see cref="ClaimsPrincipal"/> with the key's caller id + roles~ ✨💖.
/// </summary>
public sealed class ApiKeyAuthenticationHandler : AuthenticationHandler<ApiKeyOptions>
{
    private readonly IOptionsMonitor<ApiAuthOptions> authOptions;
    private readonly SessionTokens sessions;

    /// <summary>Initializes a new instance of the <see cref="ApiKeyAuthenticationHandler"/> class~ 🔑.</summary>
    /// <param name="options">The scheme options monitor.</param>
    /// <param name="logger">The logger factory.</param>
    /// <param name="encoder">The URL encoder.</param>
    /// <param name="authOptions">The live API auth options (key set).</param>
    /// <param name="sessions">Reads the tokens of callers who signed in with a key.</param>
    public ApiKeyAuthenticationHandler(
        IOptionsMonitor<ApiKeyOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IOptionsMonitor<ApiAuthOptions> authOptions,
        SessionTokens sessions)
        : base(options, logger, encoder)
    {
        this.authOptions = authOptions;
        this.sessions = sessions;
    }

    /// <summary>
    /// Finds the session token of a request: in <c>Authorization: Bearer</c>, or for a hub in the <c>access_token</c> query
    /// value, since a browser can't set headers on a WebSocket. An API key itself is never read from an address.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <returns>The token, not checked yet; <c>null</c> when there is none.</returns>
    internal static string? SessionTokenOf(HttpRequest request)
    {
        const string Bearer = "Bearer ";
        var header = request.Headers.Authorization.ToString();
        var token = header.StartsWith(Bearer, StringComparison.OrdinalIgnoreCase) ? header[Bearer.Length..].Trim()
            : request.Path.StartsWithSegments("/hubs") ? request.Query["access_token"].ToString()
            : string.Empty;
        return token.StartsWith(SessionTokens.Prefix, StringComparison.Ordinal) ? token : null;
    }

    /// <inheritdoc/>
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var presented = this.Request.Headers[AuthConstants.ApiKeyHeader].ToString();
        var session = string.IsNullOrWhiteSpace(presented) ? SessionTokenOf(this.Request) : null;
        if (string.IsNullOrWhiteSpace(presented) && session is null)
        {
            // Nothing presented — stay anonymous (the authorization layer decides if that's allowed)~
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var match = session is null ? this.authOptions.CurrentValue.FindKey(presented) : this.sessions.ReadAccess(session);
        if (match is null)
        {
            return Task.FromResult(AuthenticateResult.Fail(session is null ? "Invalid API key." : "Invalid or expired session."));
        }

        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, match.CallerId) };
        claims.AddRange(match.Roles.Select(role => new Claim(ClaimTypes.Role, role)));

        var identity = new ClaimsIdentity(claims, AuthConstants.ApiKeyScheme);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, AuthConstants.ApiKeyScheme);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}
