// <copyright file="WaitAnswerTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.UI.Execution.Components;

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
using Workflow.UI.Client.Api.Dtos;
using Workflow.UI.Client.Execution.Components;
using Workflow.UI.Client.Services;
using Xunit;

/// <summary>Plan 15, T1: answering a wait on the page of a run.</summary>
public sealed class WaitAnswerTests : UiTestContext
{
    private static readonly Guid Run = Guid.NewGuid();

    private bool answered;

    public WaitAnswerTests() => this.Services.AddSingleton(new ToastService());

    [Fact]
    public void AnAnswerIsSentAsJson_AndTheWaitIsOver()
    {
        var api = this.Api(HttpStatusCode.Accepted, """{"status":"accepted"}""");
        var cut = this.Wait(mayAnswer: true);
        cut.Find("[data-testid=wait-type-approval]").TextContent.Should().Be("refund-approval");
        cut.Find("[data-testid=wait-answer-approval]").Click();

        cut.Find("[data-testid=wait-text-approval]").Change("yes");
        cut.Find("[data-testid=wait-send-approval]").Click();
        cut.Find("[data-testid=wait-error-approval]").TextContent.Should().Contain("isn't JSON");
        api.Requests.Should().BeEmpty();

        cut.Find("[data-testid=wait-text-approval]").Change("""{ "approved": true }""");
        cut.Find("[data-testid=wait-send-approval]").Click();

        cut.WaitForAssertion(() => this.answered.Should().BeTrue());
        api.Requests.Single().RequestUri!.AbsolutePath.Should().Be($"/api/v1/waits/{Run}/approval/answer");
        api.Bodies.Single().Should().Be("""{"answer":{"approved":true}}""");
    }

    [Fact]
    public void ARefusal_IsShown_AndTheTextStays()
    {
        this.Api(HttpStatusCode.Forbidden, """{"title":"Forbidden","detail":"The wait type 'refund-approval' doesn't allow you to answer."}""");
        var cut = this.Wait(mayAnswer: true);
        cut.Find("[data-testid=wait-answer-approval]").Click();
        cut.Find("[data-testid=wait-text-approval]").Change("1");

        cut.Find("[data-testid=wait-send-approval]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid=wait-error-approval]").TextContent.Should().Contain("doesn't allow you"));
        cut.Find("[data-testid=wait-text-approval]").GetAttribute("value").Should().Be("1");
        this.answered.Should().BeFalse();
    }

    [Fact]
    public void WhoMayNotAnswer_SeesWhy_AndNoButton()
    {
        this.Api(HttpStatusCode.OK, "{}");
        var cut = this.Wait(mayAnswer: false);

        cut.FindAll("[data-testid=wait-answer-approval]").Should().BeEmpty();
        cut.Find("[data-testid=wait-reason-approval]").TextContent.Should().Be("not you");
    }

    [Theory]
    [InlineData("yes", " looks fine ", """{"answer":{"approved":true,"comment":"looks fine"}}""")]
    [InlineData("no", "", """{"answer":{"approved":false}}""")]
    public void AnApproval_ShowsWhatItAsks_AndIsDecidedWithOneClick(string button, string comment, string sent)
    {
        var api = this.Api(HttpStatusCode.Accepted, """{"status":"accepted"}""");
        var cut = this.Approval(mayAnswer: true);
        cut.Find("[data-testid=approval-question-approval]").TextContent.Trim().Should().Be("Refund 120 €?");
        cut.FindAll("[data-testid=approval-values-approval] tr").Select(r => r.TextContent).Should().Equal("amount120", "orderA-1", "lines[1,2]");
        cut.FindAll("[data-testid=wait-answer-approval]").Should().BeEmpty("nobody has to write JSON");

        cut.Find("[data-testid=approval-comment-approval]").Change(comment);
        cut.Find($"[data-testid=approval-{button}-approval]").Click();

        cut.WaitForAssertion(() => this.answered.Should().BeTrue());
        api.Bodies.Single().Should().Be(sent);
    }

    [Fact]
    public void WhoMayNotDecide_SeesTheQuestion_ButNoButtons()
    {
        this.Api(HttpStatusCode.OK, "{}");
        var cut = this.Approval(mayAnswer: false);
        cut.Find("[data-testid=approval-question-approval]").TextContent.Should().Contain("Refund");
        cut.FindAll("button").Should().BeEmpty();
        cut.Find("[data-testid=wait-reason-approval]").TextContent.Should().Be("not you");
    }

    private IRenderedComponent<WaitAnswer> Approval(bool mayAnswer) => this.Render<WaitAnswer>(p => p
        .Add(x => x.ExecutionId, Run)
        .Add(x => x.Wait, new RunWaitDto(
            "approval", DateTimeOffset.UtcNow, null, "refund", mayAnswer, mayAnswer ? null : "not you", "Refund 120 €?", System.Text.Json.JsonElement.Parse("""{"amount":120,"order":"A-1","lines":[1,2]}"""), true))
        .Add(x => x.OnAnswered, () => this.answered = true));

    private FakeHttpMessageHandler Api(HttpStatusCode status, string body)
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        this.Services.AddSingleton(new WaitsClient(handler.CreateClient()));
        return handler;
    }

    private IRenderedComponent<WaitAnswer> Wait(bool mayAnswer) => this.Render<WaitAnswer>(p => p
        .Add(x => x.ExecutionId, Run)
        .Add(x => x.Wait, new RunWaitDto("approval", DateTimeOffset.UtcNow, null, "refund-approval", mayAnswer, mayAnswer ? null : "not you"))
        .Add(x => x.OnAnswered, () => this.answered = true));
}
