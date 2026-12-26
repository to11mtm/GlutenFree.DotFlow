// <copyright file="AuditApiTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Api.V1;

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using FluentAssertions;
using Workflow.Api.Auth;
using Xunit;

/// <summary>Plan 13, G2: who changed a workflow or cancelled a run, as the API records and shows it.</summary>
public sealed class AuditApiTests : IClassFixture<ExecutionEndpointsTests.EngineApiFactory>, IClassFixture<GlobalVariableAuthTests.AuthedApiFactory>
{
    private readonly ExecutionEndpointsTests.EngineApiFactory open;
    private readonly GlobalVariableAuthTests.AuthedApiFactory authed;

    public AuditApiTests(ExecutionEndpointsTests.EngineApiFactory open, GlobalVariableAuthTests.AuthedApiFactory authed)
    {
        this.open = open;
        this.authed = authed;
    }

    [Fact]
    public async Task With_sign_in_the_row_names_the_signed_in_caller_and_only_an_admin_can_read_it()
    {
        var developer = this.Authed("dev-key-v9");
        developer.DefaultRequestHeaders.Add("X-Caller-Id", "someone-else");
        var admin = this.Authed("admin-key-v9");
        var id = await CreateAsync(developer, "builtin.passthrough");
        (await admin.DeleteAsync($"/api/v1/workflows/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await developer.PostAsync($"/api/v1/workflows/{id}/restore", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.DeleteAsync($"/api/v1/workflows/{id}?purge=true")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var rows = await RowsAsync(admin, $"targetId={id}");

        rows.Select(r => (Text(r, "action"), Text(r, "actor"), r["actorVerified"]!.GetValue<bool>())).Should().Equal(
            ("workflow.purge", "admin-user", true),
            ("workflow.restore", "developer-user", true),
            ("workflow.delete", "admin-user", true),
            ("workflow.create", "developer-user", true));
        (await developer.GetAsync("/api/v1/audit")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await RowsAsync(admin, $"targetId={id}&action=workflow.delete")).Should().ContainSingle();
    }

    [Fact]
    public async Task Without_sign_in_the_name_is_recorded_as_unverified()
    {
        var client = this.open.CreateClient();
        client.DefaultRequestHeaders.Add("X-Caller-Id", "mallory");
        client.DefaultRequestHeaders.Add("X-Correlation-Id", new string('x', 250));

        var id = await CreateAsync(client, "builtin.passthrough");

        var row = (await RowsAsync(client, $"targetId={id}")).Should().ContainSingle().Subject;
        (Text(row, "actor"), row["actorVerified"]!.GetValue<bool>()).Should().Be(("mallory", false));
        Text(row, "correlationId").Should().Be(new string('x', 200));
    }

    [Fact]
    public async Task Cancelling_a_run_records_who_did_it_on_the_run_and_in_the_log()
    {
        var client = this.open.CreateClient();
        client.DefaultRequestHeaders.Add("X-Caller-Id", "ann");
        var workflow = await CreateAsync(client, "builtin.delay");
        var started = await client.PostAsJsonAsync($"/api/v1/workflows/{workflow}/execute", new { });
        var run = (await started.Content.ReadFromJsonAsync<JsonObject>())!["executionId"]!.GetValue<string>();
        await EventuallyAsync(client, run, "Running");

        (await client.PostAsync($"/api/v1/executions/{run}/cancel", null)).StatusCode.Should().Be(HttpStatusCode.OK);

        var detail = await EventuallyAsync(client, run, "Cancelled");
        Text(detail, "error").Should().Be("Cancelled by ann");
        (await client.PostAsync($"/api/v1/executions/{run}/cancel", null)).StatusCode.Should().Be(HttpStatusCode.OK, "as before");
        var row = (await RowsAsync(client, $"targetId={run}")).Should().ContainSingle("the second cancel changed nothing").Subject;
        (Text(row, "action"), Text(row, "actor"), row["workflowRevision"]!.GetValue<int>()).Should().Be(("run.cancel", "ann", 1));
        Text((JsonObject)row["details"]!, "workflowId").Should().Be(workflow);
    }

    private static string? Text(JsonObject row, string name) => row[name]?.GetValue<string>();

    private static async Task<JsonObject[]> RowsAsync(HttpClient client, string query)
        => (await client.GetFromJsonAsync<JsonObject>("/api/v1/audit?" + query))!["items"]!.AsArray().Select(r => r!.AsObject()).ToArray();

    private static async Task<JsonObject> EventuallyAsync(HttpClient client, string run, string state)
    {
        for (var i = 0; ; i++)
        {
            var response = await client.GetAsync($"/api/v1/executions/{run}/detail");
            var detail = response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<JsonObject>() : null;
            if (detail?["state"]?.GetValue<string>() == state)
            {
                return detail;
            }

            i.Should().BeLessThan(200, $"the run should become {state}, but is {detail?["state"]}");
            await Task.Delay(50);
        }
    }

    private static async Task<string> CreateAsync(HttpClient client, string moduleId)
    {
        var response = await client.PostAsJsonAsync("/api/v1/workflows", new
        {
            name = Guid.NewGuid().ToString("N"),
            version = "1.0.0",
            nodes = new[] { new { id = "a", moduleId, name = "a", properties = moduleId == "builtin.delay" ? (object)new { durationMs = 30_000 } : new { } } },
            connections = Array.Empty<object>(),
            variables = new { },
        });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
    }

    private HttpClient Authed(string key)
    {
        var client = this.authed.CreateClient();
        client.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeader, key);
        return client;
    }
}
