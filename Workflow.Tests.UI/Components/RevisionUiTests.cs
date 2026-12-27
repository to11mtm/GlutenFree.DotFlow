// <copyright file="RevisionUiTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.UI.Components;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Bunit;
using Bunit.TestDoubles;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Tests.UI.Api;
using Workflow.UI.Client.Api;
using Workflow.UI.Client.Api.Dtos;
using Workflow.UI.Client.Designer.State;
using Workflow.UI.Client.Pages;
using Workflow.UI.Client.Services;
using Xunit;

/// <summary>Plan 13, G1: the designer saves on top of the revision it opened, and shows past runs with the revision they used.</summary>
public sealed class RevisionUiTests : TestContext
{
    private static readonly Guid WfId = Guid.NewGuid();
    private static readonly Guid RunId = Guid.NewGuid();

    private readonly FakeHttpMessageHandler handler;
    private int stored = 3;
    private int? ranRevision = 1;
    private bool revisionGone;
    private TaskCompletionSource? holdSave;

    public RevisionUiTests()
    {
        this.JSInterop.Mode = JSRuntimeMode.Loose;
        this.handler = new FakeHttpMessageHandler(this.Respond);
        var client = new HttpClient(new HoldPut(this) { InnerHandler = this.handler }) { BaseAddress = new Uri("http://localhost/") };
        this.Services.AddSingleton(new ToastService());
        this.Services.AddSingleton(new AuthState());
        this.Services.AddSingleton(new PaletteDragState());
        this.Services.AddSingleton(new DesignerClipboard());
        this.Services.AddSingleton(new Workflow.UI.Client.Scripts.State.ScriptStudioHandoff());
        this.Services.AddSingleton(new Workflow.UI.Client.Linq.State.LinqStudioHandoff());
        this.Services.AddSingleton(new ApiClientOptions { BaseUrl = "http://localhost" });
        this.Services.AddSingleton(sp => new RealTimeClient(sp.GetRequiredService<ApiClientOptions>(), TestSession.For(sp.GetRequiredService<AuthState>())));
        this.Services.AddSingleton(new WorkflowsClient(client));
        this.Services.AddSingleton(new ModulesClient(client));
        this.Services.AddSingleton(new VariablesClient(client));
        this.Services.AddSingleton(new ExecutionsClient(client));
        this.Services.AddSingleton(new WorkflowImportHandoff());
        this.Services.AddSingleton<IFileDownloader>(new NoopFileDownloader());
    }

    [Fact]
    public void Each_save_is_based_on_the_one_before()
    {
        var cut = this.Open();
        Revision(cut).Should().Be("revision 3");

        Save(cut);
        cut.WaitForAssertion(() => Revision(cut).Should().Be("revision 4"));
        Save(cut);
        cut.WaitForAssertion(() => Revision(cut).Should().Be("revision 5"));

        this.PutRevisions().Should().Equal(3, 4);
    }

    [Fact]
    public void Conflict_can_save_a_copy()
    {
        var cut = this.Open();
        this.stored = 4;
        Save(cut);

        cut.WaitForAssertion(() => cut.Find("[data-testid=save-conflict-dialog]").TextContent.Should().Contain("revision 4 is current"));
        this.stored.Should().Be(4, "nothing was overwritten");
        cut.Find("[data-testid=save-conflict-copy]").Click();

        cut.WaitForAssertion(() => this.Sent(HttpMethod.Post, "/api/v1/workflows").Should().ContainSingle());
        var copy = this.Sent(HttpMethod.Post, "/api/v1/workflows").Single();
        copy.GetProperty("name").GetString().Should().Be("wf (copy)");
        copy.GetProperty("id").GetGuid().Should().Be(Guid.Empty);
        copy.TryGetProperty("revision", out _).Should().BeFalse();
        cut.WaitForAssertion(() => this.Uri.Should().NotContain(WfId.ToString(), "it opens the copy"));
    }

    [Fact]
    public void Conflict_can_reload()
    {
        var cut = this.Open();
        this.stored = 4;
        Save(cut);
        cut.WaitForAssertion(() => cut.FindAll("[data-testid=save-conflict-reload]").Should().NotBeEmpty());

        cut.Find("[data-testid=save-conflict-reload]").Click();

        cut.WaitForAssertion(() => Revision(cut).Should().Be("revision 4"));
        cut.FindAll("[data-testid=save-conflict-dialog]").Should().BeEmpty();
    }

    [Fact]
    public void Saving_again_before_the_first_save_returns_does_not_conflict_with_itself()
    {
        var cut = this.Open();
        this.holdSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Save(cut);
        cut.WaitForAssertion(() => this.heldSaves.Should().Be(1));
        Save(cut);
        this.holdSave.SetResult();

        cut.WaitForAssertion(() => Revision(cut).Should().Be("revision 4"));
        this.PutRevisions().Should().Equal(3);
        cut.FindAll("[data-testid=save-conflict-dialog]").Should().BeEmpty();
    }

    [Fact]
    public void A_past_run_is_shown_with_the_revision_it_used_and_closing_returns_to_the_open_one()
    {
        var cut = this.Open("?execution=" + RunId);

        cut.WaitForAssertion(() => cut.FindAll("[data-node-id=rev1]").Should().NotBeEmpty());
        cut.FindAll("[data-node-id=rev3]").Should().BeEmpty();
        cut.Find("[data-testid=run-revision-note]").TextContent.Should().Contain("used revision 1").And.Contain("open one is 3");

        cut.Find("[data-testid=run-close]").Click();

        cut.WaitForAssertion(() => cut.FindAll("[data-node-id=rev3]").Should().NotBeEmpty());
        cut.FindAll("[data-testid=run-revision-note]").Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, false, "isn't recorded")]
    [InlineData(1, true, "could not be loaded")]
    public void A_past_run_whose_revision_is_unavailable_says_so(int? ran, bool gone, string expected)
    {
        this.ranRevision = ran;
        this.revisionGone = gone;

        var cut = this.Open("?execution=" + RunId);

        cut.WaitForAssertion(() => cut.Find("[data-testid=run-revision-note]").TextContent.Should().Contain(expected));
        cut.FindAll("[data-node-id=rev3]").Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(1, "revision 1")]
    [InlineData(null, "revision not recorded")]
    public void The_execution_page_names_the_revision(int? ran, string expected)
    {
        this.ranRevision = ran;

        var cut = this.RenderComponent<ExecutionDetail>(p => p.Add(x => x.ExecutionId, RunId.ToString()));

        cut.WaitForAssertion(() => cut.Find("[data-testid=detail-revision]").TextContent.Should().Be(expected));
        cut.FindAll("[data-testid=view-as-run]").Count.Should().Be(ran is null ? 0 : 1);
        if (ran is not null)
        {
            cut.Find("[data-testid=view-as-run]").Click();
            this.Uri.Should().EndWith($"/designer/{WfId}?execution={RunId}");
        }
    }

    [Fact]
    public void Export_and_import_leave_the_revision_out()
    {
        WorkflowExport.Write(Stored(3)).Should().NotContain("\"revision\"");
        WorkflowExport.Read(J(Stored(3))).Workflow!.Revision.Should().BeNull("a pasted API response isn't based on this server's current revision");
    }

    private int heldSaves;

    private string Uri => this.Services.GetRequiredService<FakeNavigationManager>().Uri;

    private static string J(object o) => JsonSerializer.Serialize(o, ApiHttp.Json);

    // The node is named after the revision, so a test can see which one is on the canvas.
    private static WorkflowDto Stored(int revision) => new(
        WfId,
        "wf",
        null,
        "1.0.0",
        new List<NodeDto> { new($"rev{revision}", "builtin.http.request", "N", new Dictionary<string, JsonElement>(), new PositionDto(100, 100)) },
        new List<ConnectionDto>(),
        new Dictionary<string, JsonElement>(),
        null,
        null,
        null,
        null,
        new List<string>(),
        Revision: revision);

    private static string Revision(IRenderedComponent<Designer> cut) => cut.Find("[data-testid=status-revision]").TextContent;

    private static void Save(IRenderedComponent<Designer> cut) => cut.Find("[data-testid=save]").Click();

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private IRenderedComponent<Designer> Open(string query = "")
    {
        this.Services.GetRequiredService<FakeNavigationManager>().NavigateTo($"/designer/{WfId}{query}");
        var cut = this.RenderComponent<Designer>(p => p.Add(x => x.Id, WfId.ToString()));
        cut.WaitForAssertion(() => cut.FindAll(query.Length == 0 ? "[data-testid=save]" : "[data-testid=run-close]").Should().NotBeEmpty());
        return cut;
    }

    private IEnumerable<JsonElement> Sent(HttpMethod method, string path) => this.handler.Requests
        .Zip(this.handler.Bodies)
        .Where(x => x.First.Method == method && x.First.RequestUri!.AbsolutePath == path)
        .Select(x => JsonDocument.Parse(x.Second).RootElement);

    private IEnumerable<int> PutRevisions()
        => this.Sent(HttpMethod.Put, $"/api/v1/workflows/{WfId}").Select(b => b.GetProperty("revision").GetInt32());

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        var workflow = $"/api/v1/workflows/{WfId}";
        if (request.Method == HttpMethod.Put && path == workflow)
        {
            var basedOn = JsonDocument.Parse(this.handler.Bodies[^1]).RootElement.GetProperty("revision").GetInt32();
            if (basedOn == this.stored)
            {
                return Ok(J(Stored(++this.stored)));
            }

            var problem = J(new { title = "Conflict", detail = $"this save is based on revision {basedOn}, but revision {this.stored} is current." });
            return new HttpResponseMessage(HttpStatusCode.Conflict)
            {
                Content = new StringContent(problem, System.Text.Encoding.UTF8, "application/problem+json"),
            };
        }

        if (path.StartsWith(workflow + "/revisions/", StringComparison.Ordinal))
        {
            return this.revisionGone
                ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") }
                : Ok(J(Stored(int.Parse(path.Split('/')[^1], System.Globalization.CultureInfo.InvariantCulture))));
        }

        var now = DateTimeOffset.UtcNow;
        return Ok(path switch
        {
            "/api/v1/modules" => J(new List<ModuleSummaryDto> { new("builtin.http.request", "HTTP", "HTTP", "d", "🌐", "1.0.0") }),
            "/api/v1/workflows/validate" => J(new WorkflowValidationDto(true, new List<WorkflowValidationIssueDto>())),
            "/api/v1/workflows" => J(Stored(1) with { Id = Guid.NewGuid() }),
            var p when p == workflow => J(Stored(this.stored)),
            var p when p.StartsWith("/api/v1/modules/", StringComparison.Ordinal) => J(new ModuleDetailsDto(
                "builtin.http.request", "HTTP", "HTTP", "d", "🌐", "1.0.0", new ModuleSchemaDto(new(), new(), new()), new List<string>())),
            var p when p.EndsWith("/detail", StringComparison.Ordinal)
                => J(new ExecutionDetailDto(RunId, WfId, "Completed", now, now, 5, null, null, null, "u", this.ranRevision)),
            var p when p.EndsWith("/nodes", StringComparison.Ordinal) => "[]",
            var p when p == $"/api/v1/executions/{RunId}"
                => J(new ExecutionStatusDto(RunId, "Completed", 100, new Dictionary<string, string>(), now, now, null, null)),
            _ => "{}",
        });
    }

    // Lets a test keep a save in flight.
    private sealed class HoldPut(RevisionUiTests test) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Put && test.holdSave is { } hold)
            {
                System.Threading.Interlocked.Increment(ref test.heldSaves);
                await hold.Task.ConfigureAwait(false);
            }

            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }
}
