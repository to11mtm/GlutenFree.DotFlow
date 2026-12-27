// <copyright file="SessionTokens.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Auth;

using System;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

/// <summary>What a sign-in with an API key, or a refresh, returns.</summary>
/// <param name="AccessToken">Sent as <c>Authorization: Bearer</c>, or as <c>access_token</c> to a hub.</param>
/// <param name="ExpiresIn">Seconds until the access token expires.</param>
/// <param name="RefreshToken">Gets the next pair; good for nothing else.</param>
/// <param name="RefreshExpiresIn">Seconds until the refresh token expires.</param>
public sealed record SessionTokenResponse(string AccessToken, int ExpiresIn, string RefreshToken, int RefreshExpiresIn)
{
    /// <summary>Gets the kind of the access token.</summary>
    public string TokenType => "Bearer";
}

/// <summary>
/// Short-lived tokens for a caller who signed in with an API key, so a browser neither keeps the key nor puts it into an address.
/// They are encrypted and signed with Data Protection and nothing is stored for them: every server with the same keys can read
/// them, and one can't be taken back by itself. Each use looks the API key up again, so removing the key from the configuration
/// ends its sessions, and a change of its roles applies at once.
/// </summary>
public sealed class SessionTokens
{
    /// <summary>What every token starts with; a JWT never does.</summary>
    public const string Prefix = "dfs_";

    private const string AccessPurpose = "DotFlow.Session.Access.v1";
    private const string RefreshPurpose = "DotFlow.Session.Refresh.v1";
    private const int LongestToken = 2048;

    private readonly IDataProtector access;
    private readonly IDataProtector refresh;
    private readonly IOptionsMonitor<ApiAuthOptions> options;
    private readonly TimeProvider time;

    /// <summary>Initializes a new instance of the <see cref="SessionTokens"/> class.</summary>
    /// <param name="provider">The Data Protection provider.</param>
    /// <param name="options">The live auth options (keys and lifetimes).</param>
    /// <param name="time">The clock.</param>
    public SessionTokens(IDataProtectionProvider provider, IOptionsMonitor<ApiAuthOptions> options, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(provider);

        // Two purposes, so that neither kind is accepted as the other.
        this.access = provider.CreateProtector(AccessPurpose);
        this.refresh = provider.CreateProtector(RefreshPurpose);
        this.options = options;
        this.time = time ?? TimeProvider.System;
    }

    /// <summary>Signs in with an API key.</summary>
    /// <param name="apiKey">The raw key.</param>
    /// <returns>The tokens; <c>null</c> when the key isn't configured.</returns>
    public SessionTokenResponse? SignIn(string? apiKey)
        => string.IsNullOrWhiteSpace(apiKey) ? null : this.Issue(this.options.CurrentValue.FindKey(apiKey));

    /// <summary>Gets the next pair of tokens.</summary>
    /// <param name="refreshToken">The refresh token.</param>
    /// <returns>The tokens; <c>null</c> when the token is wrong or expired, or its API key is gone.</returns>
    public SessionTokenResponse? Refresh(string? refreshToken) => this.Issue(this.Read(this.refresh, refreshToken));

    /// <summary>Finds the API key that an access token stands for.</summary>
    /// <param name="accessToken">The access token.</param>
    /// <returns>The key's entry; <c>null</c> when the token is wrong or expired, or its API key is gone.</returns>
    public ApiKeyEntry? ReadAccess(string? accessToken) => this.Read(this.access, accessToken);

    private SessionTokenResponse? Issue(ApiKeyEntry? key)
    {
        if (key is null)
        {
            return null;
        }

        var session = this.options.CurrentValue.Session;
        var accessLifetime = TimeSpan.FromMinutes(session.AccessTokenMinutes);
        var refreshLifetime = TimeSpan.FromDays(session.RefreshTokenDays);
        return new SessionTokenResponse(
            this.Write(this.access, key, accessLifetime),
            (int)accessLifetime.TotalSeconds,
            this.Write(this.refresh, key, refreshLifetime),
            (int)refreshLifetime.TotalSeconds);
    }

    private string Write(IDataProtector protector, ApiKeyEntry key, TimeSpan lifetime)
    {
        var expires = this.time.GetUtcNow().Add(lifetime).ToUnixTimeSeconds();
        return Prefix + WebEncoders.Base64UrlEncode(
            protector.Protect(JsonSerializer.SerializeToUtf8Bytes(new Payload(key.KeyHash, expires))));
    }

    private ApiKeyEntry? Read(IDataProtector protector, string? token)
    {
        if (token is null || token.Length > LongestToken || !token.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        Payload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<Payload>(protector.Unprotect(WebEncoders.Base64UrlDecode(token[Prefix.Length..])));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
        {
            return null;
        }

        return payload is null || this.time.GetUtcNow().ToUnixTimeSeconds() >= payload.Expires
            ? null
            : this.options.CurrentValue.ApiKeys.Find(k => string.Equals(k.KeyHash, payload.KeyHash, StringComparison.Ordinal));
    }

    private sealed record Payload(string KeyHash, long Expires);
}
