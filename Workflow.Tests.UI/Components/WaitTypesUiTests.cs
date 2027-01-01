// <copyright file="WaitTypesUiTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.UI.Components;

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

/// <summary>Plan 15, T1: the page for the types of waits.</summary>
public sealed class WaitTypesUiTests : UiTestContext
{
    private const string Types = """
        [ { "id": "payment", "displayName": "Payment", "roles": [], "callers": ["shop"], "ways": ["api"], "locked": true, "openWaits": 0 },
          { "id": "refund-approval", "displayName": null, "roles": ["RefundApprover"], "callers": [], "ways": ["api", "source:bank"], "locked": false, "openWaits": 2,
            "answers": [ { "source": "bank", "referenceFrom": "body.ref", "yesIf": "body.ok", "noIf": "!body.ok" } ] } ]
        """;

    private readonly FakeHttpMessageHandler api;

    public WaitTypesUiTests()
    {
        this.JSInterop.Mode = JSRuntimeMode.Loose;
        this.api = new FakeHttpMessageHandler(request =>
        {
            var needsConfirmation = request.Method != HttpMethod.Get
                && request.RequestUri!.AbsolutePath.EndsWith("refund-approval", System.StringComparison.Ordinal) && request.RequestUri.Query.Length == 0;
            var body = needsConfirmation
                ? """{"title":"Confirmation needed","detail":"…","needsConfirmation":true,"openWaits":2}"""
                : request.Method == HttpMethod.Put ? """{"id":"x","roles":[],"callers":[],"ways":["api"],"locked":false,"openWaits":0}""" : Types;
            return new HttpResponseMessage(needsConfirmation ? HttpStatusCode.Conflict : HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        this.Services.AddSingleton(new WaitsClient(this.api.CreateClient()));
        this.Services.AddSingleton(new ToastService());
        this.Services.AddSingleton(new AuthState());
    }

    [Fact]
    public void ATypeOfTheSettings_IsShownLocked_AndTheOthersCanBeChanged()
    {
        var cut = this.Page();

        cut.Find("[data-testid=wt-locked-payment]").TextContent.Should().Contain("🔒");
        cut.FindAll("[data-testid=wt-edit-payment], [data-testid=wt-delete-payment]").Should().BeEmpty();
        cut.Find("[data-testid=wt-rules-refund-approval]").TextContent.Should().Be("May answer: role RefundApprover, signed in; messages of bank");
        cut.Find("[data-testid=wt-open-refund-approval]").TextContent.Should().Contain("2 open waits");
        cut.FindAll("[data-testid=wt-edit-refund-approval]").Should().ContainSingle();
    }

    [Fact]
    public void AChangeThatAffectsOpenWaits_IsAskedAbout_BeforeItIsMade()
    {
        var cut = this.Page();
        cut.Find("[data-testid=wt-edit-refund-approval]").Click();
        cut.Find("[data-testid=wt-roles]").Change("RefundApprover\n Boss \n\n");
        cut.Find("[data-testid=wt-save]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid=wt-confirm]").TextContent.Should().Contain("2 open waits use this type"));
        this.api.Requests.Last().RequestUri!.Query.Should().BeEmpty();
        cut.Find("[data-testid=wt-confirm-yes]").Click();

        cut.WaitForAssertion(() => cut.FindAll("[data-testid=wt-form]").Should().BeEmpty());
        var sent = this.api.Requests.Select((r, i) => (r, Body: this.api.Bodies[i])).Last(x => x.r.Method == HttpMethod.Put);
        sent.r.RequestUri!.PathAndQuery.Should().Be("/api/v1/wait-types/refund-approval?confirm=true");
        sent.Body.Should().Be("""{"displayName":null,"roles":["RefundApprover","Boss"],"callers":[],"ways":["api"],"replaces":false,"answers":[{"source":"bank","referenceFrom":"body.ref","onlyIf":null,"answerFrom":null,"yesIf":"body.ok","noIf":"!body.ok"}]}""");
    }

    [Fact]
    public void DeletingATypeThatIsInUse_CanBeCalledOff()
    {
        var cut = this.Page();
        cut.Find("[data-testid=wt-delete-refund-approval]").Click();
        cut.WaitForAssertion(() => cut.Find("[data-testid=wt-confirm]").TextContent.Should().Contain("nobody can answer them"));

        cut.Find("[data-testid=wt-confirm-no]").Click();

        cut.FindAll("[data-testid=wt-confirm]").Should().BeEmpty();
        this.api.Requests.Count(r => r.Method == HttpMethod.Delete).Should().Be(1, "only the one that asked");
    }

    [Fact]
    public void ANewType_CannotTakeTheNameOfAnother_AndSaysWhatAnAddressMeans()
    {
        var cut = this.Page();
        cut.Find("[data-testid=wt-add]").Click();
        cut.Find("[data-testid=wt-id]").Change("payment");
        cut.Find("[data-testid=wt-save]").Click();
        cut.Find("[data-testid=wt-error]").TextContent.Should().Contain("already is");
        this.api.Requests.Should().OnlyContain(r => r.Method == HttpMethod.Get);

        cut.Find("[data-testid=wt-callers]").Change("ann");
        cut.FindAll("[data-testid=wt-address-hint]").Should().BeEmpty();
        cut.Find("[data-testid=wt-address]").Change(true);
        cut.Find("[data-testid=wt-address-hint]").Should().NotBeNull();
        cut.Find("[data-testid=wt-id]").Change("leave");
        cut.Find("[data-testid=wt-save]").Click();
        cut.WaitForAssertion(() => this.api.Bodies.Should().Contain("""{"displayName":null,"roles":[],"callers":["ann"],"ways":["api","address"],"replaces":false,"answers":[]}"""));
    }

    [Fact]
    public void ReplacingOlderApprovals_IsExplained_BeforeItIsSaved()
    {
        var cut = this.Page();
        cut.Find("[data-testid=wt-add]").Click();
        cut.Find("[data-testid=wt-id]").Change("order");
        cut.FindAll("[data-testid=wt-replaces-hint]").Should().BeEmpty();
        cut.Find("[data-testid=wt-replaces]").Change(true);
        cut.Find("[data-testid=wt-replaces-hint]").TextContent.Should().Contain("late answer");
        cut.Find("[data-testid=wt-save]").Click();
        cut.WaitForAssertion(() => this.api.Bodies.Should().Contain("""{"displayName":null,"roles":[],"callers":[],"ways":["api"],"replaces":true,"answers":[]}"""));
    }

    [Fact]
    public void HowMessagesAnswer_IsKept_WhenSomethingElseIsChanged_AndCanBeAdded()
    {
        var cut = this.Page();
        cut.Find("[data-testid=wt-edit-refund-approval]").Click();
        cut.Find("[data-testid=wt-answer-reference]").GetAttribute("value").Should().Be("body.ref");
        cut.Find("[data-testid=wt-answer-add]").Click();
        cut.FindAll("[data-testid=wt-answer-source]")[1].Change("shop");
        cut.FindAll("[data-testid=wt-answer-reference]")[1].Change(" body.order ");

        cut.Find("[data-testid=wt-save]").Click();

        cut.WaitForAssertion(() => this.api.Bodies.Should().Contain(
            """{"displayName":null,"roles":["RefundApprover"],"callers":[],"ways":["api"],"replaces":false,"answers":[{"source":"bank","referenceFrom":"body.ref","onlyIf":null,"answerFrom":null,"yesIf":"body.ok","noIf":"!body.ok"},{"source":"shop","referenceFrom":"body.order","onlyIf":null,"answerFrom":null,"yesIf":null,"noIf":null}]}"""));
    }

    private IRenderedComponent<WaitTypesSettings> Page()
    {
        var cut = this.Render<WaitTypesSettings>();
        cut.WaitForAssertion(() => cut.FindAll("[data-testid=wt-payment]").Should().ContainSingle());
        return cut;
    }
}
