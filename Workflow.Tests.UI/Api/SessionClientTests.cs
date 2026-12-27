// <copyright file="SessionClientTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.UI.Api;

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Workflow.Tests.UI.Scripts.Components;
using Workflow.UI.Client.Api;
using Workflow.UI.Client.Services;
using Xunit;

/// <summary>Signing in with an API key, and keeping the session going.</summary>
public sealed class SessionClientTests
{
    private readonly AuthState auth = new();
    private readonly InMemoryLocalStorage storage = new();
    private readonly FakeSignInServer server = new();
    private readonly TestClock clock = new();
    private readonly SessionClient session;

    public SessionClientTests()
    {
        this.server.Keys.Add("key-abc");
        this.session = new SessionClient(this.server.CreateClient(), this.auth, this.storage, this.clock);
    }

    [Fact]
    public async Task SignIn_UsesTheAccessToken_AndKeepsTheKeyNowhere()
    {
        await this.session.SignInAsync(" key-abc ", remember: true);

        (await this.session.GetTokenAsync()).Should().Be("access-1");
        this.server.Issued.Should().Be(1);
        this.storage.Store.Should().Equal(new System.Collections.Generic.Dictionary<string, string> { ["dotflow.session"] = "refresh-1" });
        this.auth.Session!.ApiKey.Should().BeNull();
    }

    [Fact]
    public async Task SignIn_WithoutRemember_SavesNothing_EvenAfterARenewal()
    {
        await this.session.SignInAsync("key-abc", remember: false);
        this.clock.Advance(TimeSpan.FromMinutes(20));

        (await this.session.GetTokenAsync()).Should().Be("access-2");
        this.storage.Store.Should().BeEmpty();
    }

    [Fact]
    public async Task RefusedKey_Throws_AndKeepsTheCredentialInUse()
    {
        this.auth.SetToken("jwt-abc");

        var signIn = () => this.session.SignInAsync("wrong", remember: true);

        (await signIn.Should().ThrowAsync<ApiException>()).Which.Error.StatusCode.Should().Be(401);
        (await this.session.GetTokenAsync()).Should().Be("jwt-abc");
        this.storage.Store.Should().BeEmpty();
    }

    [Fact]
    public async Task ShortlyBeforeItExpires_TheTokenIsRenewedOnce_ForRequestsAtTheSameTime()
    {
        await this.session.SignInAsync("key-abc", remember: true);
        this.clock.Advance(TimeSpan.FromSeconds(900 - 30));

        var tokens = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => this.session.GetTokenAsync())));

        tokens.Should().OnlyContain(t => t == "access-2");
        this.server.Issued.Should().Be(2);
        this.storage.Store["dotflow.session"].Should().Be("refresh-2");
    }

    [Fact]
    public async Task WhenTheSessionHasEnded_TheUserIsSignedOut()
    {
        await this.session.SignInAsync("key-abc", remember: true);
        this.server.ForgetSessions();
        this.clock.Advance(TimeSpan.FromMinutes(20));

        (await this.session.GetTokenAsync()).Should().BeNull();
        this.auth.HasCredential.Should().BeFalse();
        this.storage.Store.Should().BeEmpty();
    }

    [Fact]
    public async Task WhenTheServerIsDown_TheOldTokenIsUsedToItsEnd_AndTheSessionSurvives()
    {
        await this.session.SignInAsync("key-abc", remember: true);
        this.server.Down = true;
        this.clock.Advance(TimeSpan.FromSeconds(900 - 30));
        (await this.session.GetTokenAsync()).Should().Be("access-1");

        this.clock.Advance(TimeSpan.FromMinutes(5));
        await this.session.Invoking(s => s.GetTokenAsync()).Should().ThrowAsync<ApiException>();

        this.server.Down = false;
        (await this.session.GetTokenAsync()).Should().Be("access-2");
    }

    [Fact]
    public async Task ARenewal_DoesNotUndoASignOutInAnotherTab()
    {
        await this.session.SignInAsync("key-abc", remember: true);
        await SavedCredential.ClearAsync(this.storage);
        this.clock.Advance(TimeSpan.FromMinutes(20));

        await this.session.GetTokenAsync();

        this.storage.Store.Should().BeEmpty();
    }

    [Fact]
    public async Task AKeySavedByAnOlderVersion_IsReplacedByASession()
    {
        this.storage.Store["dotflow.apikey"] = "key-abc";
        await SavedCredential.RestoreAsync(this.auth, this.storage);

        (await this.session.GetTokenAsync()).Should().Be("access-1");
        this.storage.Store.Should().Equal(new System.Collections.Generic.Dictionary<string, string> { ["dotflow.session"] = "refresh-1" });
    }

    [Fact]
    public async Task ATokenRefusedEarly_IsReplaced_AndTheRequestSentAgainWithItsBody()
    {
        await this.session.SignInAsync("key-abc", remember: true);
        var api = new FakeHttpMessageHandler(r => new HttpResponseMessage(
            r.Headers.Authorization!.Parameter == "access-1" ? HttpStatusCode.Unauthorized : HttpStatusCode.OK));
        var client = this.StampedClient(api);

        var response = await client.PostAsJsonAsync("api/v1/workflows", new { name = "x" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        api.Bodies.Should().HaveCount(2).And.OnlyContain(b => b == "{\"name\":\"x\"}");
        api.Requests[^1].Headers.Authorization!.Parameter.Should().Be("access-2");
    }

    [Fact]
    public async Task ARefusedJwt_IsNotSentAgain()
    {
        this.auth.SetToken("jwt-abc");
        var api = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        (await this.StampedClient(api).GetAsync("api/v1/workflows")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        api.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ARefusedUpload_IsNotSentAgain_BecauseItsStreamWasRead()
    {
        await this.session.SignInAsync("key-abc", remember: true);
        var api = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        using var upload = new MultipartFormDataContent { { new StreamContent(new MemoryStream(new byte[3])), "file", "a.zip" } };

        (await this.StampedClient(api).PostAsync("api/v1/modules", upload)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        api.Requests.Should().ContainSingle();
        (await this.session.GetTokenAsync()).Should().Be("access-2", "the next attempt works");
    }

    private HttpClient StampedClient(FakeHttpMessageHandler api)
        => new(new AuthMessageHandler(this.session) { InnerHandler = api }) { BaseAddress = new Uri("http://localhost/") };
}
