// <copyright file="TestSession.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.UI.Api;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using Workflow.Tests.UI.Scripts.Components;
using Workflow.UI.Client.Api;

/// <summary>Builds a <see cref="SessionClient"/> for tests that aren't about signing in.</summary>
internal static class TestSession
{
    /// <summary>A client whose sign-in server refuses everything.</summary>
    /// <param name="auth">The auth state.</param>
    /// <returns>The client.</returns>
    public static SessionClient For(AuthState auth)
        => new(new FakeSignInServer().CreateClient(), auth, new InMemoryLocalStorage());
}

/// <summary>
/// The sign-in endpoints of the API: takes <see cref="Keys"/> and its own refresh tokens, and numbers the tokens it hands out
/// (<c>access-1</c>, <c>refresh-1</c>, <c>access-2</c>…).
/// </summary>
internal sealed class FakeSignInServer
{
    private readonly ConcurrentDictionary<string, bool> refreshTokens = new();
    private int issued;

    public FakeSignInServer() => this.Http = new FakeHttpMessageHandler(this.Answer);

    public FakeHttpMessageHandler Http { get; }

    public HashSet<string> Keys { get; } = new();

    public int ExpiresIn { get; set; } = 900;

    /// <summary>Gets or sets a value indicating whether the server can't be reached.</summary>
    public bool Down { get; set; }

    public int Issued => this.issued;

    public HttpClient CreateClient() => this.Http.CreateClient();

    /// <summary>What happens when the server loses its encryption keys, or the API key is removed.</summary>
    public void ForgetSessions() => this.refreshTokens.Clear();

    private HttpResponseMessage Answer(HttpRequestMessage request)
    {
        if (this.Down)
        {
            throw new HttpRequestException("connection refused");
        }

        var body = JsonDocument.Parse(this.Http.Bodies[^1]).RootElement;
        var accepted = request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/auth/token" => this.Keys.Contains(body.GetProperty("apiKey").GetString()!),
            "/api/v1/auth/refresh" => this.refreshTokens.ContainsKey(body.GetProperty("refreshToken").GetString()!),
            var other => throw new InvalidOperationException(other),
        };
        if (!accepted)
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }

        var number = Interlocked.Increment(ref this.issued);
        this.refreshTokens[$"refresh-{number}"] = true;
        var json = JsonSerializer.Serialize(new
        {
            accessToken = $"access-{number}",
            expiresIn = this.ExpiresIn,
            refreshToken = $"refresh-{number}",
            refreshExpiresIn = 86400,
            tokenType = "Bearer",
        });
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}

/// <summary>A clock that tests move.</summary>
internal sealed class TestClock : TimeProvider
{
    private DateTimeOffset now = DateTimeOffset.UtcNow;

    public void Advance(TimeSpan by) => this.now += by;

    public override DateTimeOffset GetUtcNow() => this.now;
}
