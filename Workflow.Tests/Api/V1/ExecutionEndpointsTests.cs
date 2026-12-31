// <copyright file="ExecutionEndpointsTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Api.V1;

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using LanguageExt;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Core.Models;
using Workflow.Persistence.Sqlite.Serialization;
using Xunit;

/// <summary>
/// ⚡ Phase 2.7.2 — API integration tests for execution start/status/cancel/list over SQLite + the
/// real actor engine~ ✨.
/// </summary>
public sealed class ExecutionEndpointsTests : IClassFixture<ExecutionEndpointsTests.EngineApiFactory>
{
    private static readonly JsonSerializerOptions WfJson = LanguageExtJsonConverters.CreateOptions();
    private readonly EngineApiFactory factory;

    public ExecutionEndpointsTests(EngineApiFactory factory)
    {
        this.factory = factory;
    }

    private static WorkflowDefinition PassthroughWorkflow(string name)
        => new(
            Id: Guid.Empty,
            Name: name,
            Description: null,
            Version: new Version(1, 0, 0),
            Nodes: Arr.create(new NodeDefinition("n1", "builtin.passthrough", "N1", HashMap<string, JsonElement>.Empty)),
            Connections: Arr<ConnectionDefinition>.Empty,
            Variables: HashMap<string, VariableDefinition>.Empty);

    /// <summary>Builds a POST body for a single-node passthrough workflow (shared with monitoring tests)~ 🧩.</summary>
    /// <param name="name">The workflow name.</param>
    /// <returns>JSON content ready to POST to <c>/api/v1/workflows</c>.</returns>
    public static HttpContent PassthroughWorkflowJson(string name)
        => new StringContent(JsonSerializer.Serialize(PassthroughWorkflow(name), WfJson), Encoding.UTF8, "application/json");

    private async Task<Guid> CreateWorkflowAsync(HttpClient client, string name)
    {
        var content = new StringContent(JsonSerializer.Serialize(PassthroughWorkflow(name), WfJson), Encoding.UTF8, "application/json");
        var resp = await client.PostAsync("/api/v1/workflows", content);
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task ARunThatWaits_ShowsAsWaiting_AndAnAnswerCompletesIt_WithoutACluster()
    {
        var client = this.factory.CreateClient();
        var definition = Findings.FindingDefs.Definition(new[] { Findings.FindingDefs.Node("approval", "builtin.wait", new[] { ("deadline", (object?)"2d") }) });
        var services = this.factory.Services;
        var workflow = await services.GetRequiredService<Workflow.Persistence.Abstractions.IWorkflowRepository>().CreateAsync(definition);
        var started = await client.PostAsJsonAsync($"/api/v1/workflows/{workflow}/execute", new { });
        var run = (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("executionId").GetGuid();
        async Task StateAsync(string state)
        {
            for (var i = 0; (await client.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{run}")).GetProperty("state").GetString() != state; i++)
            {
                i.Should().BeLessThan(200, "it should become {0}", state);
                await Task.Delay(100);
            }
        }

        await StateAsync("Waiting");
        var answer = services.GetRequiredService<Workflow.Engine.Cluster.IExecutionCheckpointProtector>().Protect("\"yes\""u8.ToArray());
        await services.GetRequiredService<Workflow.Persistence.Abstractions.IPersistenceProvider>().RunWaits!.SignalAsync(run, "approval", answer, Workflow.Persistence.Abstractions.Answerer.ByAddress, DateTimeOffset.UtcNow);
        services.GetRequiredService<Workflow.Api.Webhooks.WorkflowSupervisorActorRef>().ActorRef.Tell(new Workflow.Engine.Messages.WaitAnswered(run, "approval"), Akka.Actor.ActorRefs.NoSender);

        await StateAsync("Completed");
        (await client.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{run}")).GetProperty("outputs").GetProperty("approval.received").GetString().Should().Be("yes");
    }

    [Fact]
    public async Task AWorkflowWithAWaitingRun_CannotBePurged()
    {
        var client = this.factory.CreateClient();
        var wfId = await this.CreateWorkflowAsync(client, "waiting-" + Guid.NewGuid().ToString("N"));
        var history = this.factory.Services.GetRequiredService<Workflow.Persistence.Abstractions.IExecutionHistoryRepository>();
        await history.CreateExecutionAsync(new Workflow.Persistence.Models.ExecutionRecord(Guid.NewGuid(), wfId, ExecutionState.Waiting, DateTimeOffset.UtcNow));

        (await client.DeleteAsync($"/api/v1/workflows/{wfId}?purge=true")).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Execute_ReturnsAcceptedWithExecutionIdAndLocation()
    {
        var client = this.factory.CreateClient();
        var wfId = await this.CreateWorkflowAsync(client, "exec-" + Guid.NewGuid().ToString("N"));

        var resp = await client.PostAsJsonAsync($"/api/v1/workflows/{wfId}/execute", new { inputs = new { greeting = "hi" } });

        resp.StatusCode.Should().Be(HttpStatusCode.Accepted);
        resp.Headers.Location.Should().NotBeNull();
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("executionId").GetGuid().Should().NotBeEmpty();
    }

    [Fact]
    public async Task Execute_UnknownWorkflow_Returns404()
    {
        var client = this.factory.CreateClient();
        var resp = await client.PostAsJsonAsync($"/api/v1/workflows/{Guid.NewGuid()}/execute", new { inputs = new { } });
        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ExecuteSync_CompletesWithinTimeout_ReturnsFinalStatus()
    {
        var client = this.factory.CreateClient();
        var wfId = await this.CreateWorkflowAsync(client, "sync-" + Guid.NewGuid().ToString("N"));

        var resp = await client.PostAsJsonAsync($"/api/v1/workflows/{wfId}/execute/sync?timeoutSeconds=30", new { inputs = new { x = 1 } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("state").GetString().Should().Be("Completed");
    }

    [Fact]
    public async Task Status_AfterCompletion_ReturnsCompleted()
    {
        var client = this.factory.CreateClient();
        var wfId = await this.CreateWorkflowAsync(client, "status-" + Guid.NewGuid().ToString("N"));

        var start = await client.PostAsJsonAsync($"/api/v1/workflows/{wfId}/execute/sync?timeoutSeconds=30", new { inputs = new { } });
        var startBody = await start.Content.ReadFromJsonAsync<JsonElement>();
        var execId = startBody.GetProperty("executionId").GetGuid();

        var status = await client.GetAsync($"/api/v1/executions/{execId}");
        status.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await status.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("state").GetString().Should().Be("Completed");
    }

    [Fact]
    public async Task Status_UnknownExecution_Returns404()
    {
        var client = this.factory.CreateClient();
        (await client.GetAsync($"/api/v1/executions/{Guid.NewGuid()}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Cancel_UnknownExecution_Returns404()
    {
        var client = this.factory.CreateClient();
        (await client.PostAsync($"/api/v1/executions/{Guid.NewGuid()}/cancel", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ExecuteByName_ResolvesNewestActive()
    {
        var client = this.factory.CreateClient();
        var name = "named-" + Guid.NewGuid().ToString("N");
        await this.CreateWorkflowAsync(client, name);

        var resp = await client.PostAsJsonAsync($"/api/v1/workflows/execute/{name}", new { inputs = new { } });
        resp.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task ExecuteByName_Unknown_Returns404()
    {
        var client = this.factory.CreateClient();
        var resp = await client.PostAsJsonAsync($"/api/v1/workflows/execute/nope-{Guid.NewGuid():N}", new { inputs = new { } });
        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ListExecutions_ByWorkflow_ReturnsRows()
    {
        var client = this.factory.CreateClient();
        var wfId = await this.CreateWorkflowAsync(client, "list-exec-" + Guid.NewGuid().ToString("N"));
        await client.PostAsJsonAsync($"/api/v1/workflows/{wfId}/execute/sync?timeoutSeconds=30", new { inputs = new { } });

        var resp = await client.GetAsync($"/api/v1/executions?workflowId={wfId}");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("totalCount").GetInt32().Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task ListExecutions_MissingWorkflowId_Returns400()
    {
        var client = this.factory.CreateClient();
        (await client.GetAsync("/api/v1/executions")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Execute_PersistsTriggeredBy_FromCallerId()
    {
        var client = this.factory.CreateClient();
        var wfId = await this.CreateWorkflowAsync(client, "trig-" + Guid.NewGuid().ToString("N"));

        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/workflows/{wfId}/execute/sync?timeoutSeconds=30")
        {
            Content = JsonContent.Create(new { inputs = new { } }),
        };
        req.Headers.Add("X-Caller-Id", "alice");
        var start = await client.SendAsync(req);
        var startBody = await start.Content.ReadFromJsonAsync<JsonElement>();
        var execId = startBody.GetProperty("executionId").GetGuid();

        var list = await client.GetAsync($"/api/v1/executions?workflowId={wfId}");
        var body = await list.Content.ReadFromJsonAsync<JsonElement>();
        var items = body.GetProperty("items");
        var found = false;
        foreach (var item in items.EnumerateArray())
        {
            if (item.GetProperty("executionId").GetGuid() == execId)
            {
                item.GetProperty("triggeredBy").GetString().Should().Be("alice");
                found = true;
            }
        }

        found.Should().BeTrue();
    }

    [Fact]
    public async Task Detail_AfterCompletion_ReturnsProjectedRecord()
    {
        var client = this.factory.CreateClient();
        var wfId = await this.CreateWorkflowAsync(client, "detail-" + Guid.NewGuid().ToString("N"));

        var start = await client.PostAsJsonAsync($"/api/v1/workflows/{wfId}/execute/sync?timeoutSeconds=30", new { inputs = new { greeting = "hi" } });
        var execId = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("executionId").GetGuid();

        var resp = await client.GetAsync($"/api/v1/executions/{execId}/detail");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("executionId").GetGuid().Should().Be(execId);
        body.GetProperty("workflowId").GetGuid().Should().Be(wfId);
        body.GetProperty("state").GetString().Should().Be("Completed");
        body.GetProperty("durationMs").GetDouble().Should().BeGreaterThanOrEqualTo(0);
    }

    [Theory]
    [InlineData("execute")]
    [InlineData("execute/sync")]
    public async Task Execute_WhenTheServerCannotStartRuns_Returns503(string endpoint)
    {
        var refused = new Workflow.Api.Execution.StartResult(false, Guid.Empty, new[] { "The server is shutting down." }) { Unavailable = true };
        var service = new Moq.Mock<Workflow.Api.Execution.IWorkflowExecutionService>();
        service.SetReturnsDefault(Task.FromResult(refused));
        service.SetReturnsDefault(Task.FromResult<(Workflow.Api.Execution.StartResult, Workflow.Api.Execution.ExecutionStatusResult?, bool)>((refused, null, false)));
        using var host = this.factory.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton(service.Object)));

        var resp = await host.CreateClient().PostAsJsonAsync($"/api/v1/workflows/{Guid.NewGuid()}/{endpoint}", new { inputs = new { } });

        resp.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await resp.Content.ReadAsStringAsync()).Should().Contain("shutting down");
    }

    [Fact]
    public async Task ExecuteSync_ReturnsTheOutputs_AndSoDoStatusAndDetail()
    {
        var client = this.factory.CreateClient();
        var wfId = await this.CreateWorkflowAsync(client, "outputs-" + Guid.NewGuid().ToString("N"));

        var start = await client.PostAsJsonAsync($"/api/v1/workflows/{wfId}/execute/sync?timeoutSeconds=30", new { inputs = new { greeting = "hi" } });
        var result = await start.Content.ReadFromJsonAsync<JsonElement>();
        var id = result.GetProperty("executionId").GetGuid();

        foreach (var body in new[]
        {
            result,
            await client.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{id}"),
            await client.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{id}/detail"),
        })
        {
            body.GetProperty("state").GetString().Should().Be("Completed");
            body.GetProperty("outputsSaved").GetBoolean().Should().BeTrue();
            body.GetProperty("outputs").EnumerateObject().Should().NotBeEmpty().And.OnlyContain(o => o.Name.StartsWith("n1."));
            body.GetProperty("outputs").GetRawText().Should().Contain("hi");
        }
    }

    [Fact]
    public async Task ARun_HasOneRecord_UnderTheIdItWasAcceptedWith()
    {
        var client = this.factory.CreateClient();
        var wfId = await this.CreateWorkflowAsync(client, "one-record-" + Guid.NewGuid().ToString("N"));
        var start = await client.PostAsJsonAsync($"/api/v1/workflows/{wfId}/execute/sync?timeoutSeconds=30", new { inputs = new { } });
        var execId = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("executionId").GetGuid();

        var history = this.factory.Services.GetRequiredService<Workflow.Persistence.Abstractions.IExecutionHistoryRepository>();
        var runs = await history.GetExecutionsForWorkflowAsync(
            wfId, Workflow.Persistence.Models.ExecutionFilter.None, new Workflow.Persistence.Models.Pagination(1, 10));

        runs.Items.Should().ContainSingle().Which.ExecutionId.Should().Be(execId);
    }

    [Fact]
    public async Task Detail_UnknownExecution_Returns404()
    {
        var client = this.factory.CreateClient();
        (await client.GetAsync($"/api/v1/executions/{Guid.NewGuid()}/detail")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Nodes_AfterCompletion_ReturnsNodeRecords()
    {
        var client = this.factory.CreateClient();
        var wfId = await this.CreateWorkflowAsync(client, "nodes-" + Guid.NewGuid().ToString("N"));

        var start = await client.PostAsJsonAsync($"/api/v1/workflows/{wfId}/execute/sync?timeoutSeconds=30", new { inputs = new { } });
        var execId = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("executionId").GetGuid();

        var resp = await client.GetAsync($"/api/v1/executions/{execId}/nodes");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        body.ValueKind.Should().Be(JsonValueKind.Array);

        // The passthrough workflow's single node should have a persisted record.
        var found = false;
        foreach (var item in body.EnumerateArray())
        {
            item.GetProperty("nodeId").GetString().Should().NotBeNullOrEmpty();
            item.GetProperty("state").GetString().Should().NotBeNullOrEmpty();
            if (item.GetProperty("nodeId").GetString() == "n1")
            {
                found = true;
            }
        }

        found.Should().BeTrue("the passthrough node n1 should be recorded");
    }

    [Fact]
    public async Task Nodes_UnknownExecution_ReturnsEmptyArray()
    {
        var client = this.factory.CreateClient();
        var resp = await client.GetAsync($"/api/v1/executions/{Guid.NewGuid()}/nodes");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        body.ValueKind.Should().Be(JsonValueKind.Array);
        body.GetArrayLength().Should().Be(0);
    }

    /// <summary>
    /// A factory with SQLite persistence (the real actor engine boots as part of the host)~ 🗄️.
    /// </summary>
    public sealed class EngineApiFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Persistence:Provider"] = "sqlite",
                    ["Persistence:ConnectionString"] = Workflow.Tests.TestSqlite.InMemory(),
                });
            });
        }
    }
}
