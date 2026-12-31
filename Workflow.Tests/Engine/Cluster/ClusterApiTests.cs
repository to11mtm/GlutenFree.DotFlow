// <copyright file="ClusterApiTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Akka.Actor;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Builtin.Flow;
using Workflow.Persistence.Abstractions;
using Xunit;

/// <summary>Phase 4.4.7 — the status endpoint and readiness with clustering on and off.</summary>
[Collection(ClusterCollection.Name)]
public sealed class ClusterApiTests
{
    [Fact]
    public async Task ClusteringOff_StatusHasNoClusterSection_AndReadinessHasNoClusterCheck()
    {
        using var host = new Host(("Persistence:ConnectionString", TestSqlite.InMemory()));
        var client = host.CreateClient();

        var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/status");
        status.TryGetProperty("cluster", out _).Should().BeFalse();
        status.TryGetProperty("version", out _).Should().BeTrue();

        var ready = await client.GetFromJsonAsync<JsonElement>("/api/v1/health/ready");
        ready.GetProperty("components").TryGetProperty("cluster", out _).Should().BeFalse();
    }

    [Fact]
    public async Task ClusteringOn_StatusReportsTheClusterAndReadinessFollowsMembership()
    {
        var port = FreePort();
        using var host = new Host(
            ("Persistence:ConnectionString", TestSqlite.InMemory()),
            ("Cluster:Enabled", "true"),
            ("Cluster:Hostname", "127.0.0.1"),
            ("Cluster:Port", port.ToString()),
            ("Cluster:SeedNodes:0", $"akka.tcp://dotflow@127.0.0.1:{port}"),
            ("Cluster:MinimumMembers", "1"));
        var client = host.CreateClient();

        JsonElement cluster = default;
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (DateTime.UtcNow < until)
        {
            var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/status");
            if (status.TryGetProperty("cluster", out cluster) && cluster.GetProperty("selfStatus").GetString() == "Up")
            {
                break;
            }

            await Task.Delay(100);
        }

        cluster.GetProperty("selfStatus").GetString().Should().Be("Up");
        cluster.GetProperty("ready").GetBoolean().Should().BeTrue();
        cluster.GetProperty("self").GetString().Should().Be($"akka.tcp://dotflow@127.0.0.1:{port}");
        cluster.GetProperty("leader").GetString().Should().Be($"akka.tcp://dotflow@127.0.0.1:{port}");
        cluster.GetProperty("unreachable").GetArrayLength().Should().Be(0);
        var member = cluster.GetProperty("members").EnumerateArray().Should().ContainSingle().Subject;
        member.GetProperty("status").GetString().Should().Be("Up");
        member.GetProperty("self").GetBoolean().Should().BeTrue();
        member.GetProperty("roles").EnumerateArray().Select(r => r.GetString()).Should().BeEquivalentTo("api", "worker");

        var response = await client.GetAsync("/api/v1/health/ready");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var ready = await response.Content.ReadFromJsonAsync<JsonElement>();
        ready.GetProperty("components").GetProperty("cluster").GetProperty("status").GetString().Should().Be("Healthy");
    }

    [Fact]
    public async Task ClusteringOn_AWaitingRun_ShowsAsWaiting_AndAnAnswerCompletesIt()
    {
        // Plan 14, W4, with everything the server wires up itself. The node isn't in the module list before W5.
        var port = FreePort();
        using var host = new Host(
            ("Persistence:ConnectionString", TestSqlite.InMemory()),
            ("Cluster:Enabled", "true"),
            ("Cluster:Hostname", "127.0.0.1"),
            ("Cluster:Port", port.ToString()),
            ("Cluster:SeedNodes:0", $"akka.tcp://dotflow@127.0.0.1:{port}"),
            ("Cluster:MinimumMembers", "1"))
        {
            ExtraServices = s => s.AddSingleton<IWorkflowModule>(new WaitModule()),
        };
        var client = host.CreateClient();
        var definition = Workflow.Tests.Findings.FindingDefs.Definition(
            new[] { Workflow.Tests.Findings.FindingDefs.Node("approval", WaitModule.Id, new[] { ("deadline", (object?)"2d") }) });
        var workflow = await host.Server.Services.GetRequiredService<IWorkflowRepository>().CreateAsync(definition);

        var started = await client.PostAsJsonAsync($"/api/v1/workflows/{workflow}/execute", new { });
        started.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var run = (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("executionId").GetGuid();
        async Task<bool> Is(string state) => (await client.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{run}/detail")).GetProperty("state").GetString() == state;
        await ClusterHarness.Eventually(() => Is("Waiting"));
        (await client.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{run}")).GetProperty("state").GetString().Should().Be("Waiting");

        var services = host.Server.Services;
        var answer = services.GetRequiredService<IExecutionCheckpointProtector>().Protect("\"yes\""u8.ToArray());
        await services.GetRequiredService<IPersistenceProvider>().RunWaits!.SignalAsync(run, "approval", answer, Answerer.ByAddress, DateTimeOffset.UtcNow);
        services.GetRequiredService<Workflow.Api.Webhooks.WorkflowSupervisorActorRef>().ActorRef.Tell(new WaitAnswered(run, "approval"));

        await ClusterHarness.Eventually(() => Is("Completed"));
        (await client.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{run}")).GetProperty("outputs").GetProperty("approval.received").GetString().Should().Be("yes");
    }

    [Fact]
    public async Task ClusteringOn_AnAnonymousCallerWhenAuthIsRequired_GetsNoClusterSection()
    {
        var port = FreePort();
        using var host = new Host(
            ("Persistence:ConnectionString", TestSqlite.InMemory()),
            ("Api:Auth:Require", "true"),
            ("Cluster:Enabled", "true"),
            ("Cluster:Hostname", "127.0.0.1"),
            ("Cluster:Port", port.ToString()),
            ("Cluster:SeedNodes:0", $"akka.tcp://dotflow@127.0.0.1:{port}"),
            ("Cluster:MinimumMembers", "1"));
        var client = host.CreateClient();

        var response = await client.GetAsync("/api/v1/status");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var status = await response.Content.ReadFromJsonAsync<JsonElement>();
        status.TryGetProperty("cluster", out _).Should().BeFalse();
        (await response.Content.ReadAsStringAsync()).Should().NotContain("127.0.0.1");
    }

    [Fact]
    public async Task ClusteringOn_WithAnInvalidConfiguration_RefusesToStart()
    {
        using var host = new Host(("Persistence:ConnectionString", TestSqlite.InMemory()), ("Cluster:Enabled", "true"));

        var start = () => host.CreateClient();

        (await Record.ExceptionAsync(() => Task.Run(start))).Should().NotBeNull().And.Match<Exception>(e => e.ToString().Contains("SeedNodes"));
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class Host : WebApplicationFactory<Program>
    {
        private readonly (string Key, string Value)[] settings;

        public Host(params (string Key, string Value)[] settings) => this.settings = settings;

        public Action<IServiceCollection>? ExtraServices { get; init; }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            foreach (var (key, value) in this.settings)
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureServices(s => this.ExtraServices?.Invoke(s));
        }
    }
}
