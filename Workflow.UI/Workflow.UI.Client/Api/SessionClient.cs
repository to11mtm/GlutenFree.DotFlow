// <copyright file="SessionClient.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.UI.Client.Api;

using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Workflow.UI.Client.Services;

/// <summary>
/// The one place that knows which token a request needs. REST calls and the live hub both ask here right before each request or
/// (re)connect: a JWT is used as it is; an API key is exchanged once for a short-lived access token, which is renewed when it is
/// about to expire.
/// </summary>
public sealed class SessionClient
{
    private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(1);

    private readonly HttpClient http;
    private readonly AuthState auth;
    private readonly ILocalStorage storage;
    private readonly TimeProvider time;
    private readonly SemaphoreSlim renewing = new(1, 1);

    /// <summary>Initializes a new instance of the <see cref="SessionClient"/> class.</summary>
    /// <param name="http">A client for the API <b>without</b> <see cref="AuthMessageHandler"/>, which itself asks this class.</param>
    /// <param name="auth">The auth state.</param>
    /// <param name="storage">The browser storage, for a session that is remembered.</param>
    /// <param name="time">The clock.</param>
    public SessionClient(HttpClient http, AuthState auth, ILocalStorage storage, TimeProvider? time = null)
    {
        this.http = http;
        this.auth = auth;
        this.storage = storage;
        this.time = time ?? TimeProvider.System;
    }

    /// <summary>Signs in with an API key. The credential in use stays when the server refuses the key.</summary>
    /// <param name="apiKey">The raw key. It is sent once and not kept.</param>
    /// <param name="remember">Whether the session is kept in the browser.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task. It throws <see cref="ApiException"/> when the key is refused or the API can't be reached.</returns>
    public async Task SignInAsync(string apiKey, bool remember, CancellationToken ct = default)
    {
        var session = await this.RequestAsync(new ApiSession { ApiKey = apiKey.Trim(), Saved = remember }, ct);
        this.auth.SetSession(session);
        if (remember)
        {
            await SavedCredential.SaveSessionAsync(this.storage, session);
        }
    }

    /// <summary>Gets the token for the next request, after renewing it when needed.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The bearer token; <c>null</c> without a credential, or when the session has ended.</returns>
    public async Task<string?> GetTokenAsync(CancellationToken ct = default)
    {
        if (this.Usable() is { } token)
        {
            return token;
        }

        // Pages send several requests at once: one of them renews, the others wait and use its result.
        await this.renewing.WaitAsync(ct);
        try
        {
            token = this.Usable();
            if (token is not null || this.auth.Session is not { } session)
            {
                return token;
            }

            return await this.RenewAsync(session, ct);
        }
        finally
        {
            this.renewing.Release();
        }
    }

    /// <summary>
    /// Gets another token after the server refused <paramref name="refused"/>, which happens before its time is up when the server
    /// lost its encryption keys.
    /// </summary>
    /// <param name="refused">The refused token.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A different token, or <c>null</c> when there is none.</returns>
    public async Task<string?> ReplaceAsync(string refused, CancellationToken ct = default)
    {
        if (this.auth.Session is { } session && session.AccessToken == refused)
        {
            this.auth.SetSession(session with { AccessToken = null });
        }

        var token = await this.GetTokenAsync(ct);
        return token == refused ? null : token;
    }

    private string? Usable()
        => this.auth.Token
            ?? (this.auth.Session is { AccessToken: { } access } session && session.ExpiresAt - RenewBefore > this.time.GetUtcNow()
                ? access
                : null);

    private async Task<string?> RenewAsync(ApiSession old, CancellationToken ct)
    {
        ApiSession renewed;
        try
        {
            renewed = await this.RequestAsync(old, ct);
        }
        catch (ApiException ex) when (ex.Error.StatusCode == (int)HttpStatusCode.Unauthorized)
        {
            // The key or the session is no longer valid. Unless the user signed in anew meanwhile, they are signed out.
            if (old.IsSameSignIn(this.auth.Session))
            {
                this.auth.Clear();
                await SavedCredential.ForgetSessionAsync(this.storage, old);
            }

            return this.Usable();
        }
        catch (ApiException) when (old.AccessToken is not null && old.ExpiresAt > this.time.GetUtcNow())
        {
            return old.AccessToken; // No answer, but the old token has some time left.
        }

        if (!old.IsSameSignIn(this.auth.Session))
        {
            return this.Usable(); // The user signed out or in again meanwhile: that counts, not this answer.
        }

        this.auth.SetSession(renewed);
        await SavedCredential.ReplaceSessionAsync(this.storage, old, renewed);
        return renewed.AccessToken;
    }

    private async Task<ApiSession> RequestAsync(ApiSession session, CancellationToken ct)
    {
        var request = session.RefreshToken is { } refresh
            ? new HttpRequestMessage(HttpMethod.Post, "api/v1/auth/refresh") { Content = JsonContent.Create(new { refreshToken = refresh }) }
            : new HttpRequestMessage(HttpMethod.Post, "api/v1/auth/token") { Content = JsonContent.Create(new { apiKey = session.ApiKey }) };
        var tokens = await ApiHttp.SendAsync<SessionTokens>(this.http, request, ct);
        return new ApiSession
        {
            AccessToken = tokens.AccessToken,
            RefreshToken = tokens.RefreshToken,
            ExpiresAt = this.time.GetUtcNow().AddSeconds(tokens.ExpiresIn),
            Saved = session.Saved,
        };
    }

    private sealed record SessionTokens(string AccessToken, int ExpiresIn, string RefreshToken);
}
