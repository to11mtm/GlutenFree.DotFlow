// <copyright file="ProcessKillTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Api;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LanguageExt;
using Microsoft.Data.Sqlite;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Sqlite;
using Xunit;

/// <summary>Plan 13, G3, with a real server process that is killed, so nothing gets a chance to clean up.</summary>
public sealed class ProcessKillTests : IAsyncLifetime
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), $"dotflow-kill-{Guid.NewGuid():N}");
    private SqlitePersistenceProvider store = null!;
    private Server? server;

    private string ConnectionString => $"Data Source={Path.Combine(this.folder, "runs.db")}";

    private IExecutionHistoryRepository History => this.store.ExecutionHistory;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(this.folder);
        this.store = new SqlitePersistenceProvider(this.ConnectionString);
        await this.store.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        this.server?.Dispose();
        await this.store.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(this.folder, recursive: true);
        }
        catch (IOException)
        {
            // Only temporary files.
        }
    }

    [Fact]
    public async Task AfterAKill_EveryRunGetsAnEnd()
    {
        var slow = await this.store.Workflows.CreateAsync(Delay("slow", 120_000));
        var quick = await this.store.Workflows.CreateAsync(Delay("quick", 5));
        this.server = await Server.StartAsync(this.folder, this.ConnectionString);

        // One is in the middle of a node. One was accepted, and the process died before it asked the engine.
        var inANode = await this.server.ExecuteAsync(slow);
        await EventuallyAsync(async () => (await this.History.GetExecutionAsync(inANode))?.State == ExecutionState.Running);
        var accepted = Guid.NewGuid();
        await this.History.AcceptExecutionAsync(new ExecutionRecord(accepted, slow, ExecutionState.Pending, DateTimeOffset.UtcNow));

        // And many are wherever they happen to be when the process is killed: accepted, begun, or about to end.
        using var stop = new CancellationTokenSource();
        var load = Enumerable.Range(0, 8).Select(_ => this.server.ExecuteUntilItDiesAsync(quick, stop.Token)).ToArray();
        await EventuallyAsync(async () => (await this.InStateAsync(quick, ExecutionState.Completed)).Count >= 20);
        this.server.Kill();
        stop.Cancel();
        await Task.WhenAll(load);

        var completed = (await this.InStateAsync(quick, ExecutionState.Completed)).ToDictionary(r => r.ExecutionId, r => r.CompletedAt);
        (await this.History.GetExecutionAsync(inANode))!.State.Should().Be(ExecutionState.Running, "nobody was left to change it");

        this.server = await Server.StartAsync(this.folder, this.ConnectionString);

        await EventuallyAsync(async () =>
            (await this.UnfinishedAsync(ExecutionState.Pending)).Count + (await this.UnfinishedAsync(ExecutionState.Running)).Count == 0);
        (await this.History.GetExecutionAsync(inANode))!.Error.Should().Be(LeftBehindRuns.ProcessStopped);
        (await this.History.GetExecutionAsync(accepted))!.Error.Should().Be(LeftBehindRuns.NeverStarted);
        (await this.InStateAsync(quick, ExecutionState.Completed)).ToDictionary(r => r.ExecutionId, r => r.CompletedAt)
            .Should().Equal(completed, "a run that had an end keeps it, and no run is run again");
        (await this.InStateAsync(quick, ExecutionState.Failed)).Should().OnlyContain(
            r => r.Error == LeftBehindRuns.ProcessStopped || r.Error == LeftBehindRuns.NeverStarted);
    }

    [Fact]
    public async Task ARunThatWaits_OutlivesTheProcess_AndItsDeadlineComesInTheNextOne()
    {
        var waiting = await this.store.Workflows.CreateAsync(Wait("15s"));
        var forever = await this.store.Workflows.CreateAsync(Wait("2d"));
        this.server = await Server.StartAsync(this.folder, this.ConnectionString);
        var (run, other) = (await this.server.ExecuteAsync(waiting), await this.server.ExecuteAsync(forever));
        await EventuallyAsync(async () => (await this.InStateAsync(waiting, ExecutionState.Waiting)).Count + (await this.InStateAsync(forever, ExecutionState.Waiting)).Count == 2);
        this.server.Kill();
        (await this.History.GetExecutionAsync(run))!.State.Should().Be(ExecutionState.Waiting, "the deadline is still to come");

        this.server = await Server.StartAsync(this.folder, this.ConnectionString);

        await EventuallyAsync(async () => (await this.History.GetExecutionAsync(run))!.State == ExecutionState.Completed);
        (await this.History.GetNodeExecutionsAsync(run)).Select(n => (n.NodeId, n.State)).Should().BeEquivalentTo(
            new[] { ("first", NodeExecutionState.Completed), ("wait", NodeExecutionState.Completed), ("late", NodeExecutionState.Completed) }, "the first step isn't repeated");
        (await this.History.GetExecutionAsync(other))!.State.Should().Be(ExecutionState.Waiting, "the clean-up leaves it alone");

        // It keeps its row until its executor stops, a minute later. Killed before that, the row is of no use to anybody.
        (await this.store.ExecutionOwnership!.GetAsync(run)).Should().NotBeNull();
        this.server.Kill();
        this.server = await Server.StartAsync(this.folder, this.ConnectionString);
        await EventuallyAsync(async () => await this.store.ExecutionOwnership!.GetAsync(run) is null);
        (await this.History.GetExecutionAsync(run))!.State.Should().Be(ExecutionState.Completed);
        (await this.store.ExecutionOwnership!.GetAsync(other)).Should().NotBeNull();
    }

    // The moment is too short to hit, so the test takes the runs in the name of a process that is gone.
    [Fact]
    public async Task ARunThatAProcessHadJustTaken_GoesOnInTheNextOne_UnlessAStepCouldHaveBegun()
    {
        var workflow = await this.store.Workflows.CreateAsync(Wait("15s"));
        this.server = await Server.StartAsync(this.folder, this.ConnectionString);
        var (taken, begun) = (await this.server.ExecuteAsync(workflow), await this.server.ExecuteAsync(workflow));
        await EventuallyAsync(async () => (await this.InStateAsync(workflow, ExecutionState.Waiting)).Count == 2);
        this.server.Kill();
        const string Gone = LocalWaitServices.OwnerPrefix + "gone";
        var waits = this.store.RunWaits!;
        (await waits.TryWakeAsync(taken, Gone)).Should().BeTrue();
        (await waits.TryWakeAsync(begun, Gone)).Should().BeTrue();
        (await waits.SettleAsync(begun, Gone, "wait", timeOut: true, DateTimeOffset.UtcNow))!.State.Should().Be(WaitState.TimedOut);

        this.server = await Server.StartAsync(this.folder, this.ConnectionString);

        await EventuallyAsync(async () => (await this.History.GetExecutionAsync(taken))!.State == ExecutionState.Completed);
        (await this.History.GetNodeExecutionsAsync(taken)).Select(n => n.NodeId).Should().BeEquivalentTo("first", "wait", "late");
        (await this.History.GetExecutionAsync(begun))!.Error.Should().Be(LeftBehindRuns.ProcessStopped);
    }

    private static WorkflowDefinition Wait(string deadline) => new(
        Guid.Empty,
        "wait " + deadline,
        null,
        new Version(1, 0, 0),
        Arr.create(
            new NodeDefinition("first", "builtin.passthrough", "First", HashMap<string, JsonElement>.Empty),
            new NodeDefinition("wait", "builtin.wait", "Wait", HashMap<string, JsonElement>.Empty.Add("deadline", JsonSerializer.SerializeToElement(deadline))),
            new NodeDefinition("late", "builtin.passthrough", "Late", HashMap<string, JsonElement>.Empty)),
        Arr.create(new ConnectionDefinition("first", "output", "wait", "input"), new ConnectionDefinition("wait", "timedOut", "late", "input")),
        HashMap<string, VariableDefinition>.Empty);

    private static WorkflowDefinition Delay(string name, int milliseconds) => new(
        Guid.Empty,
        name,
        null,
        new Version(1, 0, 0),
        Arr.create(new NodeDefinition(
            "wait",
            "builtin.delay",
            "Wait",
            HashMap<string, JsonElement>.Empty.Add("durationMs", JsonSerializer.SerializeToElement(milliseconds)))),
        Arr<ConnectionDefinition>.Empty,
        HashMap<string, VariableDefinition>.Empty);

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(60));
            await Task.Delay(100);
        }
    }

    private async Task<IReadOnlyList<ExecutionRecord>> InStateAsync(Guid workflow, ExecutionState state)
        => (await this.History.GetExecutionsForWorkflowAsync(workflow, new ExecutionFilter { States = new[] { state } }, new Pagination(1, 10_000))).Items;

    private Task<IReadOnlyList<ExecutionRecord>> UnfinishedAsync(ExecutionState state)
        => this.History.GetExecutionsInStateAsync(state, DateTimeOffset.MaxValue, 10_000);

    /// <summary>A DotFlow server in its own process.</summary>
    private sealed class Server : IDisposable
    {
        private readonly Process process;
        private readonly HttpClient client;
        private readonly StringBuilder output = new();

        private Server(Process process, string url)
        {
            this.process = process;
            this.client = new HttpClient { BaseAddress = new Uri(url) };
        }

        public static async Task<Server> StartAsync(string folder, string connectionString)
        {
            var url = $"http://127.0.0.1:{FreePort()}";
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = folder,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in new[]
            {
                typeof(Program).Assembly.Location, "--urls", url, "--contentRoot", folder, "--environment", "Development",
                "--Persistence:Provider", "sqlite", "--Persistence:ConnectionString", connectionString,
                "--RunCleanup:PendingLimitSeconds", "2", "--RunCleanup:HostLeaseSeconds", "3",
            })
            {
                start.ArgumentList.Add(argument);
            }

            var server = new Server(Process.Start(start)!, url);
            server.process.OutputDataReceived += (_, e) => server.Keep(e.Data);
            server.process.ErrorDataReceived += (_, e) => server.Keep(e.Data);
            server.process.BeginOutputReadLine();
            server.process.BeginErrorReadLine();
            try
            {
                await EventuallyAsync(server.IsUpAsync);
            }
            catch (Exception ex)
            {
                server.Dispose();
                throw new InvalidOperationException($"The server did not start: {server.output}", ex);
            }

            return server;
        }

        public async Task<Guid> ExecuteAsync(Guid workflow, CancellationToken ct = default)
        {
            using var response = await this.client.PostAsJsonAsync($"/api/v1/workflows/{workflow}/execute", new { inputs = new { } }, ct);
            response.StatusCode.Should().Be(HttpStatusCode.Accepted);
            return (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("executionId").GetGuid();
        }

        public async Task ExecuteUntilItDiesAsync(Guid workflow, CancellationToken ct)
        {
            try
            {
                while (true)
                {
                    await this.ExecuteAsync(workflow, ct);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            {
                // It died.
            }
        }

        public void Kill()
        {
            this.process.Kill(entireProcessTree: true);
            this.process.WaitForExit();
        }

        public void Dispose()
        {
            if (!this.process.HasExited)
            {
                this.Kill();
            }

            this.process.Dispose();
            this.client.Dispose();
        }

        private static int FreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private async Task<bool> IsUpAsync()
        {
            if (this.process.HasExited)
            {
                throw new InvalidOperationException("The process ended.");
            }

            try
            {
                using var response = await this.client.GetAsync("/api/v1/workflows");
                return response.IsSuccessStatusCode;
            }
            catch (HttpRequestException)
            {
                return false;
            }
        }

        private void Keep(string? line)
        {
            lock (this.output)
            {
                this.output.AppendLine(line);
            }
        }
    }
}
