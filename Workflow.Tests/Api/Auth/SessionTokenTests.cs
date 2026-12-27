// <copyright file="SessionTokenTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Api.Auth;

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Api.Auth;
using Xunit;

/// <summary>
/// Signing in with an API key: short-lived tokens for REST and for the live hub, where a browser can't send the
/// <c>X-API-Key</c> header.
/// </summary>
public sealed class SessionTokenTests : IDisposable
{
    private const string ViewerKey = "session-viewer-key";
    private const string AdminKey = "session-admin-key";

    private readonly TestClock clock = new();
    private readonly Factory api;
    private readonly HttpClient client;

    public SessionTokenTests()
    {
        this.api = new Factory(this.clock);
        this.client = this.api.CreateClient();
    }

    [Fact]
    public async Task ASession_IsTheCallerOfItsKey_WithItsRoles()
    {
        var viewer = await this.SignInAsync(ViewerKey);
        viewer.TokenType.Should().Be("Bearer");
        viewer.ExpiresIn.Should().Be(15 * 60);

        (await this.GetStatusAsync("/api/v1/workflows", viewer.AccessToken)).Should().Be(HttpStatusCode.OK);
        (await this.GetStatusAsync("/api/v1/workflows", null)).Should().Be(HttpStatusCode.Unauthorized);
        (await this.DeleteWorkflowAsync(viewer.AccessToken)).Should().Be(HttpStatusCode.Forbidden);
        (await this.DeleteWorkflowAsync((await this.SignInAsync(AdminKey)).AccessToken)).Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("/api/v1/auth/token", "{\"apiKey\":\"wrong\"}")]
    [InlineData("/api/v1/auth/token", "{\"apiKey\":\"\"}")]
    [InlineData("/api/v1/auth/token", "{}")]
    [InlineData("/api/v1/auth/refresh", "{\"refreshToken\":\"dfs_AAAA\"}")]
    [InlineData("/api/v1/auth/refresh", "{\"refreshToken\":\"dfs_%%%\"}")]
    [InlineData("/api/v1/auth/refresh", "{}")]
    public async Task AWrongCredential_IsRefused(string path, string body)
    {
        var response = await this.client.PostAsync(path, new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Tokens_AreNotCached()
    {
        var response = await this.client.PostAsJsonAsync("/api/v1/auth/token", new { apiKey = ViewerKey });

        response.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [Fact]
    public async Task AnExpiredAccessToken_IsRefused_AndTheRefreshTokenGetsAnother()
    {
        var first = await this.SignInAsync(ViewerKey);
        this.clock.Advance(TimeSpan.FromMinutes(15));
        (await this.GetStatusAsync("/api/v1/workflows", first.AccessToken)).Should().Be(HttpStatusCode.Unauthorized);

        var second = (await this.RefreshAsync(first.RefreshToken))!;

        (await this.GetStatusAsync("/api/v1/workflows", second.AccessToken)).Should().Be(HttpStatusCode.OK);
        this.clock.Advance(TimeSpan.FromDays(14));
        (await this.RefreshAsync(second.RefreshToken)).Should().BeNull("the refresh token expires as well");
    }

    [Fact]
    public async Task NeitherKindOfToken_WorksAsTheOther()
    {
        var tokens = await this.SignInAsync(ViewerKey);

        (await this.GetStatusAsync("/api/v1/workflows", tokens.RefreshToken)).Should().Be(HttpStatusCode.Unauthorized);
        (await this.RefreshAsync(tokens.AccessToken)).Should().BeNull();
    }

    [Fact]
    public async Task RemovingTheKey_EndsItsSessions()
    {
        var tokens = await this.SignInAsync(ViewerKey);

        this.api.Change("Api:Auth:ApiKeys:0:KeyHash", ApiKeyHasher.Hash("another key"));

        (await this.GetStatusAsync("/api/v1/workflows", tokens.AccessToken)).Should().Be(HttpStatusCode.Unauthorized);
        (await this.RefreshAsync(tokens.RefreshToken)).Should().BeNull();
    }

    [Fact]
    public async Task Hub_AsABrowserConnects_TakesASession()
    {
        var token = (await this.SignInAsync(ViewerKey)).AccessToken;
        await using var hub = this.BrowserConnection(() => Task.FromResult<string?>(token));

        await hub.StartAsync();

        hub.State.Should().Be(HubConnectionState.Connected);
        await hub.InvokeAsync("SubscribeToExecution", Guid.NewGuid());
    }

    [Theory]
    [InlineData(ViewerKey, false)]
    [InlineData(AdminKey, true)]
    public async Task Hub_SubscribeToAll_NeedsAnAdminKey(string key, bool allowed)
    {
        var token = (await this.SignInAsync(key)).AccessToken;
        await using var hub = this.BrowserConnection(() => Task.FromResult<string?>(token));
        await hub.StartAsync();

        var subscribe = () => hub.InvokeAsync("SubscribeToAll");

        if (allowed)
        {
            await subscribe.Should().NotThrowAsync();
        }
        else
        {
            (await subscribe.Should().ThrowAsync<HubException>()).WithMessage("*requires the admin policy*");
        }
    }

    [Fact]
    public async Task Hub_RefusesAnExpiredSession_AndConnectsWithARenewedOne()
    {
        var tokens = await this.SignInAsync(ViewerKey);
        this.clock.Advance(TimeSpan.FromMinutes(15));

        await using var expired = this.BrowserConnection(() => Task.FromResult<string?>(tokens.AccessToken));
        await expired.Invoking(h => h.StartAsync()).Should().ThrowAsync<HttpRequestException>();

        await using var renewed = this.BrowserConnection(async () => (await this.RefreshAsync(tokens.RefreshToken))!.AccessToken);
        await renewed.StartAsync();
        renewed.State.Should().Be(HubConnectionState.Connected);
    }

    [Fact]
    public async Task HubSocket_ChecksTheTokenInTheAddress()
    {
        var tokens = await this.SignInAsync(ViewerKey);
        var sockets = this.api.Server.CreateWebSocketClient();
        Task<WebSocket> Connect(string query) => sockets.ConnectAsync(new Uri("ws://localhost/hubs/workflow" + query), CancellationToken.None);

        using (var socket = await Connect("?access_token=" + Uri.EscapeDataString(tokens.AccessToken)))
        {
            socket.State.Should().Be(WebSocketState.Open);
        }

        foreach (var refused in new[] { string.Empty, "?access_token=" + ViewerKey, "?access_token=" + tokens.RefreshToken })
        {
            await FluentActions.Awaiting(() => Connect(refused)).Should().ThrowAsync<InvalidOperationException>(refused).WithMessage("*401*");
        }
    }

    [Fact]
    public async Task ATokenInTheAddress_IsForHubsOnly()
    {
        var token = (await this.SignInAsync(ViewerKey)).AccessToken;

        (await this.GetStatusAsync("/api/v1/workflows?access_token=" + Uri.EscapeDataString(token), null)).Should().Be(HttpStatusCode.Unauthorized);
    }

    public void Dispose()
    {
        this.client.Dispose();
        this.api.Dispose();
    }

    private async Task<SessionTokenResponse> SignInAsync(string key)
    {
        var response = await this.client.PostAsJsonAsync("/api/v1/auth/token", new { apiKey = key });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<SessionTokenResponse>())!;
    }

    private async Task<SessionTokenResponse?> RefreshAsync(string token)
    {
        var response = await this.client.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = token });
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<SessionTokenResponse>();
    }

    private Task<HttpStatusCode> GetStatusAsync(string path, string? token) => this.SendAsync(HttpMethod.Get, path, token);

    private Task<HttpStatusCode> DeleteWorkflowAsync(string token)
        => this.SendAsync(HttpMethod.Delete, $"/api/v1/workflows/{Guid.NewGuid()}", token);

    private async Task<HttpStatusCode> SendAsync(HttpMethod method, string path, string? token)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token);
        using var response = await this.client.SendAsync(request);
        return response.StatusCode;
    }

    /// <summary>Negotiates with a header and opens the socket with nothing but the address, as SignalR does in a browser.</summary>
    private HubConnection BrowserConnection(Func<Task<string?>> token)
        => new HubConnectionBuilder().WithUrl(new Uri(this.api.Server.BaseAddress, "/hubs/workflow"), options =>
        {
            options.AccessTokenProvider = token;
            options.HttpMessageHandlerFactory = _ => this.api.Server.CreateHandler();
            options.Transports = HttpTransportType.WebSockets;
            options.WebSocketFactory = async (context, ct) =>
            {
                var address = new UriBuilder(context.Uri);
                address.Query = address.Query.TrimStart('?') + "&access_token=" + Uri.EscapeDataString((await token())!);
                return await this.api.Server.CreateWebSocketClient().ConnectAsync(address.Uri, ct);
            };
        }).Build();

    private sealed class TestClock : TimeProvider
    {
        private TimeSpan ahead;

        public void Advance(TimeSpan by) => this.ahead += by;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + this.ahead;
    }

    private sealed class Factory : WebApplicationFactory<Program>
    {
        private readonly TimeProvider clock;

        public Factory(TimeProvider clock) => this.clock = clock;

        public void Change(string setting, string value)
        {
            var configuration = (IConfigurationRoot)this.Services.GetRequiredService<IConfiguration>();
            configuration[setting] = value;
            configuration.Reload();
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Persistence:Provider"] = "sqlite",
                ["Persistence:ConnectionString"] = Workflow.Tests.TestSqlite.InMemory(),
                ["Api:Auth:Require"] = "true",
                ["Api:Auth:ApiKeys:0:KeyHash"] = ApiKeyHasher.Hash(ViewerKey),
                ["Api:Auth:ApiKeys:0:CallerId"] = "viewer-user",
                ["Api:Auth:ApiKeys:0:Roles:0"] = AuthConstants.ViewerRole,
                ["Api:Auth:ApiKeys:1:KeyHash"] = ApiKeyHasher.Hash(AdminKey),
                ["Api:Auth:ApiKeys:1:CallerId"] = "admin-user",
                ["Api:Auth:ApiKeys:1:Roles:0"] = AuthConstants.AdminRole,
            }));
            builder.ConfigureTestServices(services => services.AddSingleton(this.clock));
        }
    }
}
