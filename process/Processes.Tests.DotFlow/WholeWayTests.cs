// <copyright file="WholeWayTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests.DotFlow;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentAssertions;
using Processes.Core;
using Processes.Store;

/// <summary>A DotFlow workflow asks, waits, and goes on with the answer. Both servers are real, and die at the worst moments.</summary>
public abstract class WholeWay : IAsyncLifetime
{
    // What DotFlow says about a run that it was working on when it was killed: single servers don't continue those (plan 14, "When a server dies").
    private const string KilledWhileRunning = "The process stopped before the result was saved. Some steps may have run.";

    private protected static readonly Actor Anna = new(new Seat(new PersonRef("local", "anna"), [new GroupRef("local", "data-owners")]), []);

    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("processes-dotflow-");
    private readonly HttpClient http = new();

    private protected ServerProgram DotFlow { get; private set; } = null!;

    private protected ServerProgram Processes { get; private set; } = null!;

    private protected TaskStore Tasks { get; private set; } = null!;

    private protected string Key { get; private set; } = null!;

    /// <inheritdoc/>
    public async Task InitializeAsync()
    {
        this.DotFlow = new ServerProgram(ServerProgram.Find("Workflow.Api", "Workflow.Api"), "/api/v1/workflows", new Dictionary<string, string>
        {
            ["Persistence:Provider"] = "sqlite",
            ["Persistence:ConnectionString"] = $"Data Source={Path.Combine(this.folder.FullName, "dotflow.db")}",
            ["Signals:PublicUrl"] = "{url}",
            ["Http:Outbound:Default:Mode"] = "Unrestricted",
            ["Waits:Types:import-approval:Ways:0"] = "address",
        });
        var file = Path.Combine(this.folder.FullName, "processes.db");
        this.Processes = new ServerProgram(ServerProgram.Find("process/Processes.Api", "Processes.Api"), "/api/v1/tasks/x", new Dictionary<string, string>
        {
            ["Database:Kind"] = "sqlite",
            ["Database:File"] = file,
            ["Types:Folder"] = Path.Combine(ServerProgram.Top.FullName, "process", "examples", "types"),
            ["Answers:Allowed:0"] = this.DotFlow.Url + "/api/v1/signals/",
            ["Work:EverySeconds"] = "0.2",
        });
        this.Key = Regex.Match(await this.Processes.CommandAsync("system", "add", "dotflow"), "[A-Za-z0-9_-]{30,}").Value;
        this.Key.Should().NotBeEmpty();
        await Task.WhenAll(this.DotFlow.StartAsync(), this.Processes.StartAsync());
        this.Tasks = new TaskStore(ProcessesDatabase.Sqlite(file), "default");
    }

    /// <inheritdoc/>
    public Task DisposeAsync()
    {
        this.DotFlow.Dispose();
        this.Processes.Dispose();
        this.http.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        this.folder.Delete(recursive: true);
        return Task.CompletedTask;
    }

    // address → ask → wait → after
    private protected async Task<(Guid Run, Guid Task)> AskAsync(string name)
    {
        object Node(string id, string module, object properties) => new { id, moduleId = module, name = id, properties };
        object Edge(string source, string port, string target) => new { sourceNodeId = source, sourcePortName = port, targetNodeId = target, targetPortName = "input" };
        var values = new { rows = 4212, added = 180, changed = 3995, removed = 37, last = 212, file = "prices.csv", sample = Array.Empty<object>() };
        var body = new { type = "import-approval", key = name, subject = name, correlationId = name, values, answerTo = "{{address.address}}" };
        var created = await this.PostAsync("/api/v1/workflows", new
        {
            name = "ask-" + name,
            version = "1.0.0",
            nodes = new[]
            {
                Node("address", "builtin.signal-address", new { @for = "wait" }),
                Node("ask", "builtin.http.request", new { url = this.Processes.Url + "/api/v1/tasks", method = "POST", headers = new { Authorization = "Bearer " + this.Key }, body }),
                Node("wait", "builtin.wait", new { deadline = "2d" }),
                Node("after", "builtin.passthrough", new { }),
            },
            connections = new[] { Edge("address", "address", "ask"), Edge("ask", "statusCode", "wait"), Edge("wait", "received", "after") },
        });
        var run = (await this.PostAsync($"/api/v1/workflows/{created.GetProperty("id").GetGuid()}/execute", new { })).GetProperty("executionId").GetGuid();
        await this.UntilAsync(run, "Waiting");
        var ask = (await this.http.GetFromJsonAsync<JsonElement>($"{this.DotFlow.Url}/api/v1/executions/{run}/nodes")).EnumerateArray().Single(n => n.GetProperty("nodeId").GetString() == "ask").GetProperty("outputs");
        ask.GetProperty("statusCode").GetInt32().Should().Be(201, ask.ToString());
        var said = ask.GetProperty("body");
        return (run, (said.ValueKind == JsonValueKind.String ? JsonElement.Parse(said.GetString()!) : said).GetProperty("id").GetGuid());
    }

    // As a person would, once people can sign in (step S6).
    private protected async Task DecideAsync(Guid task, string outcome)
        => (await this.Tasks.ChangeAsync(task, t => TaskDecisions.Answer(t, Anna, outcome, "Because", DateTimeOffset.UtcNow), DateTimeOffset.UtcNow)).Refused.Should().BeNull();

    // Whether the run went on to its end. The answer arrived in any case.
    private protected async Task<bool> CompletedAsync(Guid run, Guid task, string outcome, bool mayBeKilled = false)
    {
        var completed = await this.UntilAsync(run, "Completed", mayBeKilled);

        if (completed)
        {
            var nodes = await this.http.GetFromJsonAsync<JsonElement>($"{this.DotFlow.Url}/api/v1/executions/{run}/nodes");
            var got = nodes.EnumerateArray().Single(n => n.GetProperty("nodeId").GetString() == "after").GetProperty("inputs").GetProperty("input");
            (got.GetProperty("outcome").GetString(), got.GetProperty("agreed").GetBoolean(), got.GetProperty("taskId").GetGuid()).Should().Be((outcome, outcome == "approve", task));
        }

        // The note comes after the delivery, so it can take a moment longer.
        for (var i = 0; i < 900 && (await this.Tasks.ReadAsync(task))!.Task.Told is null; i++)
        {
            await Task.Delay(100);
        }

        (await this.Tasks.ReadAsync(task))!.Task.Told.Should().BeOneOf([TellResult.Delivered, TellResult.NobodyWaits], "it was sent once more if the first time couldn't be noted, and then the run can be over");
        return completed;
    }

    private protected async Task<bool> UntilAsync(Guid run, string state, bool mayBeKilled = false)
    {
        var last = string.Empty;
        for (var i = 0; i < 900; i++)
        {
            last = await this.http.GetStringAsync($"{this.DotFlow.Url}/api/v1/executions/{run}/detail");
            var detail = JsonElement.Parse(last);
            var now = detail.GetProperty("state").GetString();
            if (now == state)
            {
                return true;
            }

            if (mayBeKilled && now == "Failed" && detail.GetProperty("error").GetString() == KilledWhileRunning)
            {
                return false;
            }

            if (now is "Failed" or "Cancelled")
            {
                break;
            }

            await Task.Delay(100);
        }

        throw new InvalidOperationException($"The run isn't {state}: {last}\n{string.Join('\n', this.Processes.Said.TakeLast(20))}");
    }

    private protected Task<JsonElement> GetAsync(string path) => this.http.GetFromJsonAsync<JsonElement>(this.DotFlow.Url + path);

    private protected Task<JsonElement> PostAsync(string path, object body) => this.SendAsync(HttpMethod.Post, path, body);

    private protected async Task<JsonElement> SendAsync(HttpMethod method, string path, object body)
    {
        using var request = new HttpRequestMessage(method, this.DotFlow.Url + path) { Content = JsonContent.Create(body) };
        using var response = await this.http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return response.IsSuccessStatusCode ? JsonElement.Parse(text) : throw new InvalidOperationException($"{(int)response.StatusCode} {text}");
    }
}

/// <summary>One run at a time.</summary>
public sealed class OneRunTests : WholeWay
{
    [Fact]
    public async Task TheRunGoesOn_WithWhatWasDecided()
    {
        var (run, task) = await this.AskAsync("one");
        await this.DecideAsync(task, "approve");
        await this.CompletedAsync(run, task, "approve");
        string.Concat(this.Processes.Said).Should().NotContain("/signals/", "the address is a secret");
    }

    // The approval step does by itself what takes three steps in the other tests.
    [Theory]
    [InlineData("approve", "yes")]
    [InlineData("reject", "no")]
    public async Task WithTheApprovalStep_TheRunGoesOnTheRightWay_AlsoIfDotFlowWasDownMeanwhile(string outcome, string way)
    {
        object Node(string id, string module, object properties) => new { id, moduleId = module, name = id, properties };
        object Edge(string port, string target) => new { sourceNodeId = "ask", sourcePortName = port, targetNodeId = target, targetPortName = "input" };
        var values = new { rows = 4212, added = 180, changed = 3995, removed = 37, last = 212, file = "prices.csv", sample = Array.Empty<object>() };
        var created = await this.PostAsync("/api/v1/workflows", new
        {
            name = "one-step-" + outcome,
            version = "1.0.0",
            nodes = new[]
            {
                Node("ask", "builtin.approval", new { type = "import-approval", question = "Import?", values, askBy = "task", url = this.Processes.Url, bearerToken = this.Key, askedBy = "local:sam", deadline = "2d" }),
                Node("yes", "builtin.passthrough", new { }),
                Node("no", "builtin.passthrough", new { }),
            },
            connections = new[] { Edge("approved", "yes"), Edge("rejected", "no") },
        });
        var run = (await this.PostAsync($"/api/v1/workflows/{created.GetProperty("id").GetGuid()}/execute", new { })).GetProperty("executionId").GetGuid();
        await this.UntilAsync(run, "Waiting");
        var task = (await this.Tasks.InboxAsync(Anna)).Lines.Single().Id;
        await this.DotFlow.KillAsync();
        await this.DecideAsync(task, outcome);
        await this.DotFlow.StartAsync();

        await this.UntilAsync(run, "Completed");

        var nodes = (await this.GetAsync($"/api/v1/executions/{run}/nodes")).EnumerateArray().ToDictionary(n => n.GetProperty("nodeId").GetString()!);
        nodes.Keys.Should().BeEquivalentTo("ask", way);
        nodes[way].GetProperty("inputs").GetProperty("input").GetProperty("comment").GetString().Should().Be("Because");
    }

    [Fact]
    public async Task DotFlowIsDown_WhenItIsDecided()
    {
        var (run, task) = await this.AskAsync("one");
        await this.DotFlow.KillAsync();
        await this.DecideAsync(task, "reject");
        await Task.Delay(1000);
        (await this.Tasks.ReadAsync(task))!.Task.Told.Should().BeNull("nobody took the answer yet");
        await this.DotFlow.StartAsync();
        await this.CompletedAsync(run, task, "reject");
    }

    [Fact]
    public async Task TheTaskServiceIsDown_BeforeItCanSend()
    {
        var (run, task) = await this.AskAsync("one");
        await this.Processes.KillAsync();
        await this.DecideAsync(task, "approve");
        await this.Processes.StartAsync();
        await this.CompletedAsync(run, task, "approve");
    }
}

/// <summary>Many runs, while both servers are killed again and again.</summary>
/// <param name="output">Where it says how many runs completed.</param>
public sealed class ManyRunsTests(Xunit.Abstractions.ITestOutputHelper output) : WholeWay
{
    [Fact]
    public async Task ManyRuns_WhileBothKeepDying_AllGetTheirAnswer()
    {
        const int Runs = 24;
        var asked = new List<(Guid Run, Guid Task)>();
        for (var i = 0; i < Runs; i++)
        {
            asked.Add(await this.AskAsync($"k{i}"));
        }

        var random = new Random(1);
        var deciding = Task.Run(async () =>
        {
            foreach (var (n, (_, task)) in asked.Index())
            {
                await this.DecideAsync(task, n % 3 == 0 ? "reject" : "approve");
                await Task.Delay(250);
            }
        });
        for (var i = 0; i < 6; i++)
        {
            var victim = i % 2 == 0 ? this.Processes : this.DotFlow;
            await Task.Delay(random.Next(50, 900));
            await victim.KillAsync();
            await victim.StartAsync();
        }

        await deciding;
        var completed = 0;
        foreach (var (n, (run, task)) in asked.Index())
        {
            completed += await this.CompletedAsync(run, task, n % 3 == 0 ? "reject" : "approve", mayBeKilled: true) ? 1 : 0;
        }

        output.WriteLine($"{completed} of {Runs} runs completed. DotFlow was killed while it was working on the others.");
        completed.Should().BeGreaterThan(Runs / 2);
    }
}
