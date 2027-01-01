// <copyright file="MessageSourcesUiTests.cs" company="GlutenFree">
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

/// <summary>Plan 15a, T3: the page for message sources.</summary>
public sealed class MessageSourcesUiTests : UiTestContext
{
    private const string Aside = "0198c0de-0000-7000-8000-000000000001";

    private const string Sources = """
        [ { "id": "bank", "kind": "webhook", "signature": "hmac-sha256", "enabled": true, "workflows": null, "locked": true, "address": "https://x/messages/bank",
            "usedByWorkflows": [ { "id": "0198c0de-0000-7000-8000-000000000009", "name": "Refunds" } ], "usedByTypes": ["refund"], "setAside": 1 },
          { "id": "orders", "kind": "webhook", "signature": "github", "idFrom": "body.x", "enabled": false, "workflows": ["0198c0de-0000-7000-8000-000000000009"], "locked": false, "address": "/messages/orders",
            "usedByWorkflows": [], "usedByTypes": [], "setAside": 0 },
          { "id": "stock", "kind": "nats", "connection": "events", "stream": "STOCK", "startWith": "new", "enabled": true, "workflows": null, "locked": false, "address": null,
            "usedByWorkflows": [], "usedByTypes": [], "setAside": 0, "receiver": { "state": "waiting", "since": "2027-01-01T10:00:00Z", "problem": "NATS is away.", "lastMessageAt": null } } ]
        """;

    private const string Messages = $$"""
        { "items": [ { "id": "{{Aside}}", "messageId": "m-1", "receivedAt": "2027-01-01T10:00:00Z", "outcome": "setAside", "detail": "Nobody waits.", "body": { "a": 1 }, "headers": { "x-kind": "k" } },
                     { "id": "0198c0de-0000-7000-8000-000000000002", "messageId": null, "receivedAt": "2027-01-01T09:00:00Z", "outcome": "started", "detail": "Started.", "body": "text", "headers": {} } ],
          "totalCount": 2, "page": 1, "pageSize": 50, "totalPages": 1 }
        """;

    private readonly FakeHttpMessageHandler api;
    private string sources = Sources;
    private string tried = """{ "messageId": null, "problem": null, "rules": [] }""";

    public MessageSourcesUiTests()
    {
        this.JSInterop.Mode = JSRuntimeMode.Loose;
        this.api = new FakeHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var (status, body) = (request.Method.Method, path) switch
            {
                ("DELETE", _) when path.EndsWith("/orders", StringComparison.Ordinal) && request.RequestUri.Query.Length == 0
                    => (HttpStatusCode.Conflict, """{"title":"Confirmation needed","detail":"Used by the workflow 'Refunds'. Repeat the request with ?confirm=true to go on.","needsConfirmation":true}"""),
                ("GET", _) when path.EndsWith("/messages", StringComparison.Ordinal) => (HttpStatusCode.OK, Messages),
                ("GET", "/api/v1/message-kinds") => (HttpStatusCode.OK, MessageKindsJson.All),
                ("GET", "/api/v1/message-connections") => (HttpStatusCode.OK, """[ { "id": "events", "kind": "nats", "locked": false }, { "id": "cloud", "kind": "aws", "locked": false } ]"""),
                ("GET", _) => (HttpStatusCode.OK, this.sources),
                ("POST", _) when path.EndsWith("/try", StringComparison.Ordinal) => (HttpStatusCode.OK, this.tried),
                ("POST", _) => (HttpStatusCode.OK, """{"outcome":"answered","detail":"x"}"""),
                _ => (HttpStatusCode.OK, "{}"),
            };
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        this.Services.AddSingleton(new MessageSourcesClient(this.api.CreateClient()));
        this.Services.AddSingleton(new MessageConnectionsClient(this.api.CreateClient()));
        this.Services.AddSingleton(new ToastService());
        this.Services.AddSingleton(new AuthState());
    }

    [Fact]
    public void ASource_SaysWhereToSend_WhoUsesIt_AndWhatNeedsALook()
    {
        var cut = this.Page();
        cut.Find("[data-testid=ms-address-bank]").TextContent.Should().Be("https://x/messages/bank");
        cut.Find("[data-testid=ms-use-bank]").TextContent.Should().Be("Its messages: starts Refunds; answers refund");
        cut.Find("[data-testid=ms-aside-bank]").TextContent.Should().Contain("1 message was set aside");
        cut.FindAll("[data-testid=ms-edit-bank], [data-testid=ms-delete-bank], [data-testid=ms-aside-orders]").Should().BeEmpty();
        cut.Find("[data-testid=ms-use-orders]").TextContent.Should().Be("Nobody uses it yet.");
    }

    [Fact]
    public void AddingOne_SendsWhatWasEntered()
    {
        var cut = this.Page();
        cut.Find("[data-testid=ms-add]").Click();
        cut.Find("[data-testid=ms-id]").Change("bank");
        cut.Find("[data-testid=ms-save]").Click();
        cut.Find("[data-testid=ms-error]").TextContent.Should().Contain("already is");
        cut.Find("[data-testid=ms-id]").Change("shop");
        cut.Find("[data-testid=ms-secret]").Change("0123456789abcdef");
        cut.Find("[data-testid=ms-workflows]").Change("not an id");
        cut.Find("[data-testid=ms-save]").Click();
        cut.Find("[data-testid=ms-error]").TextContent.Should().Contain("id looks like");
        cut.Find("[data-testid=ms-workflows]").Change(string.Empty);
        cut.Find("[data-testid=ms-save]").Click();

        cut.WaitForAssertion(() => this.api.Bodies.Should().Contain("""{"kind":"webhook","signature":"hmac-sha256","secret":"0123456789abcdef","idFrom":null,"enabled":true,"workflows":null}"""));
    }

    [Fact]
    public void Editing_KeepsTheSecret_AndDeletingAsksFirst()
    {
        var cut = this.Page();
        cut.Find("[data-testid=ms-edit-orders]").Click();
        cut.Find("[data-testid=ms-secret]").GetAttribute("value").Should().BeNullOrEmpty();
        cut.Find("[data-testid=ms-enabled]").Change(true);
        cut.Find("[data-testid=ms-save]").Click();
        cut.WaitForAssertion(() => this.api.Bodies.Should().Contain(
            """{"kind":"webhook","signature":"github","secret":null,"idFrom":"body.x","enabled":true,"workflows":["0198c0de-0000-7000-8000-000000000009"]}"""));

        cut.WaitForElement("[data-testid=ms-delete-orders]").Click();
        cut.WaitForElement("[data-testid=ms-confirm]").TextContent.Should().Contain("Used by the workflow 'Refunds'.").And.NotContain("?confirm");
        cut.Find("[data-testid=ms-confirm-yes]").Click();
        cut.WaitForAssertion(() => this.api.Requests.Should().Contain(r => r.Method == HttpMethod.Delete && r.RequestUri!.Query == "?confirm=true"));
    }

    [Fact]
    public void ASourceThatIsListenedTo_SaysHowItIsDoing_AndLooksAgainUntilItWorks()
    {
        var cut = this.Page();
        cut.Find("[data-testid=ms-receiver-stock]").TextContent.Should().Be("⚠ Not listening, trying again: NATS is away.");
        cut.Find("[data-testid=ms-settings-stock]").TextContent.Should().Be("Connection: events · Stream: STOCK · Begin with: New ones");
        cut.FindAll("[data-testid=ms-address-stock], [data-testid=ms-receiver-bank]").Should().BeEmpty();

        this.sources = Sources.Replace("\"waiting\"", "\"listening\"", StringComparison.Ordinal).Replace("\"NATS is away.\"", "null", StringComparison.Ordinal);
        cut.WaitForAssertion(() => cut.Find("[data-testid=ms-receiver-stock]").TextContent.Should().Be("🟢 Listening"), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void AnotherKind_HasItsOwnSettings_AndItsConnections()
    {
        var cut = this.Page();
        cut.Find("[data-testid=ms-add]").Click();
        cut.Find("[data-testid=ms-kind]").Change("nats");
        cut.FindAll("[data-testid=ms-secret]").Should().BeEmpty();
        cut.Find("[data-testid=ms-help]").TextContent.Should().Contain("no signature");
        cut.FindAll("[data-testid=ms-connection] option").Select(o => o.GetAttribute("value")).Should().Equal(string.Empty, "events");
        cut.Find("[data-testid=ms-id]").Change("parts");
        cut.Find("[data-testid=ms-connection]").Change("events");
        cut.Find("[data-testid=ms-stream]").Change(" PARTS ");
        cut.Find("[data-testid=ms-save]").Click();
        cut.WaitForAssertion(() => this.api.Bodies.Should().Contain("""{"kind":"nats","connection":"events","stream":"PARTS","startWith":"all","enabled":true,"workflows":null}"""));
    }

    [Fact]
    public void AMessageThatCame_CanBeTried_AndTriedAgainForReal()
    {
        this.tried = """
            { "messageId": "m-1", "problem": null, "rules": [
              { "kind": "start", "name": "Refunds", "fits": false, "problem": null },
              { "kind": "answer", "name": "refund", "fits": true, "problem": null, "reference": "r", "executionId": "0198c0de-0000-7000-8000-000000000007", "approved": false } ] }
            """;
        var cut = this.Page();
        cut.Find("[data-testid=ms-open-bank]").Click();
        cut.WaitForElement($"[data-testid=ms-message-{Aside}]").TextContent.Should().Contain("set aside").And.Contain("Nobody waits.");

        cut.Find("[data-testid=ms-sample]").Change("{");
        cut.Find("[data-testid=ms-try]").Click();
        cut.Find("[data-testid=ms-try-error]").TextContent.Should().Contain("isn't JSON");
        cut.Find($"[data-testid=ms-use-message-{Aside}]").Click();
        cut.Find("[data-testid=ms-try]").Click();

        cut.WaitForElement("[data-testid=ms-tried]").TextContent.Should().Contain("This would happen:").And.Contain("Its id: m-1")
            .And.Contain("starts Refunds: not for it").And.Contain("answers refund: no for run 0198c0de-0000-7000-8000-000000000007");
        this.api.Bodies.Should().Contain("""{"body":{"a":1},"headers":{"x-kind":"k"},"id":"m-1"}""");
        cut.Find($"[data-testid=ms-retry-{Aside}]").Click();
        cut.WaitForAssertion(() => this.api.Requests.Should().Contain(r => r.RequestUri!.AbsolutePath == $"/api/v1/message-sources/bank/messages/{Aside}/retry"));
    }

    private IRenderedComponent<MessageSourcesSettings> Page()
    {
        var cut = this.Render<MessageSourcesSettings>();
        cut.WaitForAssertion(() => cut.FindAll("[data-testid=ms-bank]").Should().ContainSingle());
        return cut;
    }
}
