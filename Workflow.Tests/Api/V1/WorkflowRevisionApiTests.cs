// <copyright file="WorkflowRevisionApiTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Api.V1;

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

/// <summary>Plan 13, G1: every save is a numbered revision, a stale save is refused, and a run names the revision it used.</summary>
public sealed class WorkflowRevisionApiTests : IClassFixture<ExecutionEndpointsTests.EngineApiFactory>
{
    private readonly HttpClient client;

    public WorkflowRevisionApiTests(ExecutionEndpointsTests.EngineApiFactory factory) => this.client = factory.CreateClient();

    [Fact]
    public async Task Save_from_a_stale_revision_is_refused_and_changes_nothing()
    {
        var mine = await this.CreateAsync();
        var theirs = mine.DeepClone().AsObject();
        theirs["description"] = "theirs";
        (await this.SaveAsync(theirs))["revision"]!.GetValue<int>().Should().Be(2);

        mine["description"] = "mine";
        var refused = await this.PutAsync(mine);

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("based on revision 1").And.Contain("revision 2 is current");
        (await this.GetAsync(Url(mine)))["description"]!.GetValue<string>().Should().Be("theirs");
    }

    [Fact]
    public async Task Save_without_a_revision_works_as_before()
    {
        var workflow = await this.CreateAsync();
        workflow.Remove("revision");

        await this.SaveAsync(workflow);
        (await this.SaveAsync(workflow))["revision"]!.GetValue<int>().Should().Be(3);
    }

    [Fact]
    public async Task Revisions_are_listed_and_readable()
    {
        var workflow = await this.CreateAsync();
        workflow["description"] = "second";
        await this.SaveAsync(workflow);

        var list = await this.GetAsync(Url(workflow) + "/revisions");
        list["items"]!.AsArray().Select(r => r!["revision"]!.GetValue<int>()).Should().Equal(2, 1);
        list["items"]![0]!["savedBy"]!.GetValue<string>().Should().NotBeEmpty();
        (await this.GetAsync(Url(workflow) + "/revisions/1"))["description"].Should().BeNull();
        (await this.GetAsync(Url(workflow) + "/revisions/2"))["description"]!.GetValue<string>().Should().Be("second");

        (await this.client.GetAsync(Url(workflow) + "/revisions/3")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await this.client.GetAsync($"/api/v1/workflows/{Guid.NewGuid()}/revisions")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_run_still_names_its_revision_after_another_save_and_old_ones_can_be_run()
    {
        var workflow = await this.CreateAsync();
        var first = await this.RunAsync(workflow, string.Empty);
        workflow["nodes"]!.AsArray().Add(Node("b"));
        await this.SaveAsync(workflow);

        (await this.RevisionOfRunAsync(first)).Should().Be(1);
        (await this.RevisionOfRunAsync(await this.RunAsync(workflow, string.Empty))).Should().Be(2);

        var pinned = await this.RunAsync(workflow, "&revision=1");
        (await this.RevisionOfRunAsync(pinned)).Should().Be(1);
        (await this.client.GetFromJsonAsync<JsonArray>($"/api/v1/executions/{pinned}/nodes"))!
            .Select(n => n!["nodeId"]!.GetValue<string>()).Should().Equal("a");
        var runs = await this.GetAsync($"/api/v1/executions?workflowId={workflow["id"]}");
        runs["items"]!.AsArray().Select(r => r!["workflowRevision"]!.GetValue<int>()).Should().BeEquivalentTo(new[] { 1, 1, 2 });
    }

    [Theory]
    [InlineData("/execute")]
    [InlineData("/execute/sync")]
    public async Task Running_a_missing_revision_starts_nothing(string action)
    {
        var workflow = await this.CreateAsync();

        var refused = await this.client.PostAsJsonAsync(Url(workflow) + action + "?revision=7", new { });

        refused.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("no revision 7");
        (await this.GetAsync($"/api/v1/executions?workflowId={workflow["id"]}"))["totalCount"]!.GetValue<int>().Should().Be(0);
    }

    private static string Url(JsonObject workflow) => $"/api/v1/workflows/{workflow["id"]}";

    private static JsonObject Node(string id) => new()
    {
        ["id"] = id,
        ["moduleId"] = "builtin.passthrough",
        ["name"] = id,
        ["properties"] = new JsonObject(),
    };

    private static StringContent Json(JsonObject body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    private async Task<JsonObject> CreateAsync()
    {
        var body = new JsonObject
        {
            ["name"] = Guid.NewGuid().ToString("N"),
            ["version"] = "1.0.0",
            ["nodes"] = new JsonArray(Node("a")),
            ["connections"] = new JsonArray(),
            ["variables"] = new JsonObject(),
        };
        var created = await this.client.PostAsync("/api/v1/workflows", Json(body));
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    private Task<HttpResponseMessage> PutAsync(JsonObject workflow) => this.client.PutAsync(Url(workflow), Json(workflow));

    private async Task<JsonObject> SaveAsync(JsonObject workflow)
    {
        var saved = await this.PutAsync(workflow);
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        return (await saved.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    private async Task<JsonObject> GetAsync(string url) => (await this.client.GetFromJsonAsync<JsonObject>(url))!;

    private async Task<string> RunAsync(JsonObject workflow, string query)
    {
        var run = await this.client.PostAsJsonAsync(Url(workflow) + "/execute/sync?timeoutSeconds=30" + query, new { });
        run.StatusCode.Should().Be(HttpStatusCode.OK, await run.Content.ReadAsStringAsync());
        return (await run.Content.ReadFromJsonAsync<JsonObject>())!["executionId"]!.GetValue<string>();
    }

    private async Task<int?> RevisionOfRunAsync(string id)
        => (await this.GetAsync($"/api/v1/executions/{id}/detail"))["workflowRevision"]?.GetValue<int>();
}
