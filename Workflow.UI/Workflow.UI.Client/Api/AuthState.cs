// <copyright file="AuthState.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.UI.Client.Api;

using System;

/// <summary>
/// 🔐 Phase 3.3.a.0 — Holds the caller's credential (JWT bearer or API key) for the session
/// (D9). Framework-free: <c>SavedCredential</c> reads it from <c>localStorage</c> at startup and the
/// settings page writes it there, not this class. The <see cref="AuthMessageHandler"/> and <see cref="RealTimeClient"/> read from it~ ✨.
/// </summary>
public sealed class AuthState
{
    private string? token;
    private ApiSession? session;

    /// <summary>Raised when the credential changes, and when a session is renewed.</summary>
    public event Action? Changed;

    /// <summary>Gets the pasted JWT, if any.</summary>
    public string? Token => this.token;

    /// <summary>Gets the session of a user who signed in with an API key, if any. Ask <see cref="SessionClient"/> for its token.</summary>
    public ApiSession? Session => this.session;

    /// <summary>Gets a value indicating whether there is any credential.</summary>
    public bool HasCredential => this.token is not null || this.session is not null;

    /// <summary>Uses a JWT (and forgets a session)~ 🎫.</summary>
    /// <param name="value">The JWT; blank for none.</param>
    public void SetToken(string? value)
    {
        this.token = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (this.token is not null)
        {
            this.session = null;
        }

        this.Changed?.Invoke();
    }

    /// <summary>Uses a session (and forgets a JWT).</summary>
    /// <param name="value">The session.</param>
    public void SetSession(ApiSession value)
    {
        this.session = value;
        this.token = null;
        this.Changed?.Invoke();
    }

    /// <summary>Clears any credential~ 🧹.</summary>
    public void Clear()
    {
        this.token = null;
        this.session = null;
        this.Changed?.Invoke();
    }
}

/// <summary>A sign-in with an API key: the tokens that the server gave for it.</summary>
public sealed record ApiSession
{
    /// <summary>Gets a key that was not exchanged yet: only for one that an older version saved in the browser.</summary>
    public string? ApiKey { get; init; }

    /// <summary>Gets the token that requests send; <c>null</c> when it has to be fetched first.</summary>
    public string? AccessToken { get; init; }

    /// <summary>Gets the token that gets the next pair.</summary>
    public string? RefreshToken { get; init; }

    /// <summary>Gets when <see cref="AccessToken"/> expires, by this browser's clock.</summary>
    public DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Gets a value indicating whether the user asked to stay signed in on this device.</summary>
    public bool Saved { get; init; }

    /// <summary>Tells whether another session still is this one, whatever happened to its access token.</summary>
    /// <param name="other">The other session.</param>
    /// <returns><c>true</c> when both renew with the same credential.</returns>
    public bool IsSameSignIn(ApiSession? other)
        => other is not null && other.RefreshToken == this.RefreshToken && other.ApiKey == this.ApiKey;

    /// <summary>Leaves the secrets out.</summary>
    /// <returns>A text for logs.</returns>
    public override string ToString() => $"{nameof(ApiSession)} until {this.ExpiresAt:O}";
}
