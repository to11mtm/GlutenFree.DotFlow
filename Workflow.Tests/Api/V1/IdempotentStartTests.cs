// <copyright file="IdempotentStartTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Api.V1;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Api.Execution;
using Workflow.Api.V1;
using Workflow.Core.Models;
using Workflow.Engine.Messages;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Xunit;

/// <summary>Plan 13, G5, with the real engine: a repeated start request is the same run.</summary>
public sealed class IdempotentStartTests : IClassFixture<ExecutionEndpointsTests.EngineApiFactory>, IAsyncLifetime
{
    private readonly ExecutionEndpointsTests.EngineApiFactory factory;
    private readonly HttpClient client;
    private readonly string key = "key " + Guid.NewGuid();
    private readonly ConcurrentDictionary<Guid, bool> started = new();

    public IdempotentStartTests(ExecutionEndpointsTests.EngineApiFactory factory)
    {
        this.factory = factory;
        this.client = factory.CreateClient();
    }

    private IExecutionHistoryRepository History => this.factory.Services.GetRequiredService<IExecutionHistoryRepository>();

    public Task InitializeAsync() => Task.CompletedTask;

    // The host is stopped after the last test; no run should still be going then.
    public Task DisposeAsync() => Task.WhenAll(this.started.Keys.Select(this.EndedAsync));

    [Fact]
    public async Task TwentyParallelStartsWithOneKey_AreOneRun()
    {
        var workflow = await this.WorkflowAsync();

        var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => this.StartAsync($"{workflow}/execute", "{}")));

        answers.Should().OnlyContain(a => a.Status == HttpStatusCode.Accepted);
        answers.Select(a => a.Id).Distinct().Should().ContainSingle();
        answers.Count(a => !a.Replayed).Should().Be(1);
        await this.EndedAsync(answers[0].Id);
        (await this.RunsAsync(workflow)).Should().ContainSingle();
        (await this.TimesTheNodeRanAsync(answers[0].Id)).Should().Be(1);
    }

    [Fact]
    public async Task ARepeatedRequest_GetsTheResultOfTheFirst_HoweverItsJsonIsWritten()
    {
        var workflow = await this.WorkflowAsync();
        var first = await this.StartAsync($"{workflow}/execute/sync", """{"inputs":{"a":1,"b":{"x":[1,2],"y":"hi"}}}""");

        var again = await this.StartAsync($"{workflow}/execute/sync", """{ "inputs": { "b": { "y": "hi", "x": [1, 2] }, "a": 1 } }""");

        (first.Replayed, again.Replayed, again.Status).Should().Be((false, true, HttpStatusCode.OK));
        again.Id.Should().Be(first.Id);
        again.Body.GetProperty("outputs").GetRawText().Should().Be(first.Body.GetProperty("outputs").GetRawText()).And.Contain("hi");
        (await this.RunsAsync(workflow)).Should().ContainSingle();
    }

    [Theory]
    [InlineData("""{"inputs":{"a":2}}""", "")]
    [InlineData("""{"inputs":{"a":[2,1]}}""", "")]
    [InlineData("""{"inputs":{"a":1},"variableWriteMode":"dual"}""", "")]
    [InlineData("""{"inputs":{"a":1},"correlationId":"other"}""", "")]
    [InlineData("""{"inputs":{"a":1}}""", "?revision=1")]
    public async Task TheSameKeyForAnotherRequest_IsRefused(string body, string query)
    {
        var workflow = await this.WorkflowAsync();
        (await this.StartAsync($"{workflow}/execute", """{"inputs":{"a":1}}""")).Status.Should().Be(HttpStatusCode.Accepted);

        var other = await this.StartAsync($"{workflow}/execute{query}", body);

        other.Status.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await this.StartAsync($"{await this.WorkflowAsync()}/execute", """{"inputs":{"a":1}}""")).Status.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await this.RunsAsync(workflow)).Should().ContainSingle();
    }

    [Fact]
    public async Task AnotherCallersKey_IsAnotherKey()
    {
        var workflow = await this.WorkflowAsync();
        var first = await this.StartAsync($"{workflow}/execute", "{}", caller: "ann");

        var second = await this.StartAsync($"{workflow}/execute", "{}", caller: "eve");

        second.Replayed.Should().BeFalse();
        second.Id.Should().NotBe(first.Id);
    }

    [Fact]
    public async Task ARunWhoseServerDiedBeforeStartingIt_IsStartedByTheRepeatedRequest_Once()
    {
        // What a server leaves behind that is killed between Accept and asking the engine.
        var workflow = await this.WorkflowAsync();
        var inputs = new Dictionary<string, object?>();
        var options = new ExecutionStartOptions("system");
        var run = Guid.NewGuid();
        await this.History.AcceptExecutionAsync(new ExecutionRecord(
            run, workflow, ExecutionState.Pending, DateTimeOffset.UtcNow, WorkflowRevision: 1,
            Request: new StartReference(workflow.ToString(), this.key).ToRecord(inputs, options, null)));

        var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => this.StartAsync($"{workflow}/execute", "{}")));

        answers.Should().OnlyContain(a => a.Id == run && a.Replayed);
        (await this.EndedAsync(run)).State.Should().Be(ExecutionState.Completed);
        (await this.TimesTheNodeRanAsync(run)).Should().Be(1);
    }

    [Fact]
    public async Task ByName_TheKeyWorks_AfterTheWorkflowIsGone()
    {
        var name = "named-" + Guid.NewGuid().ToString("N");
        var workflow = await this.WorkflowAsync(name);
        var first = await this.StartAsync($"execute/{name}", "{}");
        first.Status.Should().Be(HttpStatusCode.Accepted);
        await this.EndedAsync(first.Id);
        (await this.client.DeleteAsync($"/api/v1/workflows/{workflow}")).EnsureSuccessStatusCode();

        var again = await this.StartAsync($"execute/{name}", "{}");

        (again.Status, again.Id, again.Replayed).Should().Be((HttpStatusCode.Accepted, first.Id, true));
        (await this.StartAsync($"execute/{name}", "{}", key: "another")).Status.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task TheCallersReference_IsShown_AndFindsTheRuns()
    {
        var reference = "ticket " + Guid.NewGuid();
        var body = JsonSerializer.Serialize(new { correlationId = reference, onBehalfOf = "bob" });
        var first = await this.StartAsync($"{await this.WorkflowAsync()}/execute", body, key: "1" + this.key);
        var second = await this.StartAsync($"{await this.WorkflowAsync()}/execute", body, key: null);

        var found = await this.client.GetFromJsonAsync<JsonElement>($"/api/v1/executions?correlationId={Uri.EscapeDataString(reference)}");
        found.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("executionId").GetGuid()).Should().BeEquivalentTo(new[] { first.Id, second.Id });
        found.GetProperty("items")[0].GetProperty("correlationId").GetString().Should().Be(reference);

        var detail = await this.client.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{second.Id}/detail");
        (detail.GetProperty("correlationId").GetString(), detail.GetProperty("onBehalfOf").GetString(), detail.GetProperty("triggeredBy").GetString())
            .Should().Be((reference, "bob", "system"));
        detail.GetRawText().Should().NotContain("hash").And.NotContain("salt");
        (await this.client.GetAsync("/api/v1/executions")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(201, 1, HttpStatusCode.BadRequest)]
    [InlineData(200, 200, HttpStatusCode.Accepted)]
    [InlineData(1, 201, HttpStatusCode.BadRequest)]
    [InlineData(1, 0, HttpStatusCode.BadRequest)]
    public async Task TooLongOrEmptyReferences_AreRefused(int keyLength, int correlationLength, HttpStatusCode expected)
    {
        var workflow = await this.WorkflowAsync();
        var body = JsonSerializer.Serialize(new { correlationId = new string('c', correlationLength) });

        (await this.StartAsync($"{workflow}/execute", body, key: new string('k', keyLength))).Status.Should().Be(expected);
        (await this.RunsAsync(workflow)).Count.Should().Be(expected == HttpStatusCode.Accepted ? 1 : 0);
    }

    [Fact]
    public async Task AControlCharacter_IsRefused_BecauseAStoreMightNotTakeIt()
        => (await this.StartAsync($"{await this.WorkflowAsync()}/execute", "{\"correlationId\":\"a\\u0000b\"}")).Status.Should().Be(HttpStatusCode.BadRequest);

    private async Task<Guid> WorkflowAsync(string? name = null)
    {
        var created = await this.client.PostAsync(
            "/api/v1/workflows", ExecutionEndpointsTests.PassthroughWorkflowJson(name ?? "idem-" + Guid.NewGuid().ToString("N")));
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private Task<Answer> StartAsync(string path, string body, string caller = "system") => this.StartAsync(path, body, this.key, caller);

    private async Task<Answer> StartAsync(string path, string body, string? key, string caller = "system")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/workflows/{path}") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Caller-Id", caller);
        if (key is not null)
        {
            request.Headers.Add(ExecutionEndpoints.IdempotencyKeyHeader, key);
        }

        using var response = await this.client.SendAsync(request);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        var id = json.TryGetProperty("executionId", out var value) ? value.GetGuid() : Guid.Empty;
        if (id != Guid.Empty)
        {
            this.started[id] = true;
        }

        return new Answer(
            response.StatusCode,
            id,
            response.Headers.Contains(ExecutionEndpoints.ReplayedHeader),
            json);
    }

    private async Task<ExecutionRecord> EndedAsync(Guid run)
    {
        for (var i = 0; i < 300; i++)
        {
            if (await this.History.GetExecutionAsync(run) is { } record && record.State.IsTerminal())
            {
                return record;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Run {run} did not end.");
    }

    private async Task<int> TimesTheNodeRanAsync(Guid run)
        => (await this.History.GetNodeExecutionsAsync(run)).Count(n => n.NodeId == "n1");

    private async Task<IReadOnlyList<ExecutionRecord>> RunsAsync(Guid workflow)
        => (await this.History.FindExecutionsAsync(workflow, ExecutionFilter.None, new Pagination(1, 50))).Items;

    private sealed record Answer(HttpStatusCode Status, Guid Id, bool Replayed, JsonElement Body);
}
