// <copyright file="MessageConnectionsUiTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.UI.Components;

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using Bunit;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Tests.UI.Api;
using Workflow.UI.Client.Api;
using Workflow.UI.Client.Pages;
using Workflow.UI.Client.Services;
using Xunit;

/// <summary>Plan 15a, T4: the page for connections to message brokers.</summary>
public sealed class MessageConnectionsUiTests : UiTestContext
{
    private const string Connections = """
        [ { "id": "events", "kind": "nats", "locked": true, "url": "nats://one:4222", "signIn": "token", "usedBySources": ["orders"], "usedByWorkflows": [ { "id": "0198c0de-0000-7000-8000-000000000009", "name": "Refunds" } ] },
          { "id": "other", "kind": "nats", "locked": false, "url": "nats://two:4222", "signIn": "token", "usedBySources": [], "usedByWorkflows": [] } ]
        """;

    private readonly FakeHttpMessageHandler api;
    private string connections = Connections;
    private bool asks = true;

    public MessageConnectionsUiTests()
    {
        this.JSInterop.Mode = JSRuntimeMode.Loose;
        this.api = new FakeHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var (status, body) = (request.Method.Method, path) switch
            {
                ("GET", "/api/v1/message-kinds") => (HttpStatusCode.OK, MessageKindsJson.All),
                ("GET", _) when request.RequestUri.Query == "?use=true" => (HttpStatusCode.OK, this.connections),
                ("GET", _) => (HttpStatusCode.OK, "[]"),
                ("POST", _) => (HttpStatusCode.OK, """{ "works": false, "detail": "NATS doesn't accept the sign-in." }"""),
                _ when this.asks && request.RequestUri.Query.Length == 0
                    => (HttpStatusCode.Conflict, """{"title":"Confirmation needed","detail":"Used by the source 'orders'. Repeat the request with ?confirm=true to go on.","needsConfirmation":true}"""),
                _ => (HttpStatusCode.OK, "{}"),
            };
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        this.Services.AddSingleton(new MessageConnectionsClient(this.api.CreateClient()));
        this.Services.AddSingleton(new ToastService());
        this.Services.AddSingleton(new AuthState());
    }

    [Fact]
    public void AConnection_SaysWhereItLeads_AndWhoUsesIt()
    {
        var cut = this.Page();
        cut.Find("[data-testid=mc-settings-events]").TextContent.Should().Be("Address: nats://one:4222 · Sign in with: Token");
        cut.Find("[data-testid=mc-use-events]").TextContent.Should().Be("Used for: messages for orders; questions of Refunds");
        cut.Find("[data-testid=mc-use-other]").TextContent.Should().Be("Nobody uses it yet.");
        cut.FindAll("[data-testid=mc-edit-events], [data-testid=mc-delete-events]").Should().BeEmpty("the server's settings have it");
        cut.Find("[data-testid=mc-test-events]").Click();
        cut.WaitForElement("[data-testid=mc-tested-events]").TextContent.Should().Be("⚠ NATS doesn't accept the sign-in.");
    }

    [Fact]
    public void WhoeverIsNoAdministrator_SeesNamesOnly()
    {
        this.connections = """[ { "id": "events", "kind": "nats", "locked": true } ]""";
        this.Page().Find("[data-testid=mc-use-events]").TextContent.Should().Be("Only an administrator can change it.");
    }

    [Fact]
    public void AddingOne_ShowsWhatItsSignInNeeds_AndTriesItAtOnce()
    {
        this.asks = false;
        var cut = this.Page();
        cut.Find("[data-testid=mc-add]").Click();
        cut.FindAll("[data-testid=mc-token], [data-testid=mc-credentials]").Should().BeEmpty();
        cut.Find("[data-testid=mc-signin]").Change("credentials");
        cut.Find("[data-testid=mc-credentials]").TagName.Should().Be("TEXTAREA");
        cut.Find("[data-testid=mc-signin]").Change("token");
        cut.Find("[data-testid=mc-token]").GetAttribute("type").Should().Be("password");
        cut.Find("[data-testid=mc-token]").Change("s3cret");
        cut.Find("[data-testid=mc-url]").Change("nats://three:4222");
        cut.Find("[data-testid=mc-save]").Click();
        cut.Find("[data-testid=mc-error]").TextContent.Should().Contain("a name");
        cut.Find("[data-testid=mc-id]").Change("other");
        cut.Find("[data-testid=mc-save]").Click();
        cut.Find("[data-testid=mc-error]").TextContent.Should().Contain("already is");
        cut.Find("[data-testid=mc-id]").Change("third");
        cut.Find("[data-testid=mc-save]").Click();

        cut.WaitForAssertion(() => this.api.Requests.Should().Contain(r => r.RequestUri!.AbsolutePath == "/api/v1/message-connections/third/test"));
        this.api.Bodies.Should().Contain("""{"kind":"nats","url":"nats://three:4222","signIn":"token","token":"s3cret","credentials":null,"workflows":null}""");
    }

    [Fact]
    public void Changing_KeepsTheSecret_AndAsksIfSomebodyUsesIt()
    {
        var cut = this.Page();
        cut.Find("[data-testid=mc-edit-other]").Click();
        cut.Find("[data-testid=mc-url]").GetAttribute("value").Should().Be("nats://two:4222");
        cut.Find("[data-testid=mc-token]").GetAttribute("value").Should().BeNullOrEmpty();
        cut.Find("[data-testid=mc-save]").Click();
        cut.WaitForElement("[data-testid=mc-confirm]").TextContent.Should().Contain("Used by the source 'orders'.").And.NotContain("?confirm");
        cut.Find("[data-testid=mc-confirm-yes]").Click();
        cut.WaitForAssertion(() => this.api.Requests.Should().Contain(r => r.Method == HttpMethod.Put && r.RequestUri!.Query == "?confirm=true"));
        this.api.Bodies.Should().Contain("""{"kind":"nats","url":"nats://two:4222","signIn":"token","token":null,"credentials":null,"workflows":null}""");
    }

    [Fact]
    public void AnAdministrator_CanLimitWhoAsks()
    {
        const string Workflow = "0198c0de-0000-7000-8000-000000000009";
        this.asks = false;
        this.connections = $$"""[ { "id": "events", "kind": "nats", "locked": false, "url": "nats://one:4222", "signIn": "none", "workflows": ["{{Workflow}}"], "usedBySources": [], "usedByWorkflows": [] } ]""";
        var cut = this.Page();
        cut.Find("[data-testid=mc-limit-events]").TextContent.Should().Be("🔒 Only 1 workflow may ask through it");
        cut.Find("[data-testid=mc-edit-events]").Click();
        cut.Find("[data-testid=mc-workflows]").GetAttribute("value").Should().Be(Workflow);
        cut.Find("[data-testid=mc-workflows]").Change("not an id");
        cut.Find("[data-testid=mc-save]").Click();
        cut.Find("[data-testid=mc-error]").TextContent.Should().Contain("id looks like");
        cut.Find("[data-testid=mc-workflows]").Change(Workflow);
        cut.Find("[data-testid=mc-save]").Click();
        cut.WaitForAssertion(() => this.api.Bodies.Should().Contain(b => b.Contains($"\"workflows\":[\"{Workflow}\"]")));
    }

    private IRenderedComponent<MessageConnectionsSettings> Page()
    {
        var cut = this.Render<MessageConnectionsSettings>();
        cut.WaitForAssertion(() => cut.FindAll("[data-testid=mc-events]").Should().ContainSingle());
        return cut;
    }
}
