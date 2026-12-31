// <copyright file="SignalApiTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Api.V1;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Event;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Workflow.Api.Auth;
using Workflow.Api.Execution;
using Workflow.Api.RealTime;
using Workflow.Api.V1;
using Workflow.Engine.Messages;
using Workflow.Modules.Abstractions;
using Xunit;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

/// <summary>Plan 14, W6, end to end: the real server and engine, and another system that gets the address and answers.</summary>
public sealed class SignalApiTests : IAsyncLifetime
{
    private const string AdminKey = "signal-admin-key";

    private readonly ConcurrentQueue<string> received = new();
    private WebApplication receiver = null!;
    private Factory server = null!;
    private HttpClient admin = null!;
    private HttpClient stranger = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        this.receiver = builder.Build();
        this.receiver.Run(async context =>
        {
            using var reader = new StreamReader(context.Request.Body);
            this.received.Enqueue(context.Request.Method == "GET" ? context.Request.Query["answer"].ToString() : JsonDocument.Parse(await reader.ReadToEndAsync()).RootElement.GetProperty("answerAt").GetString()!);
        });
        await this.receiver.StartAsync();
        this.server = new Factory("https://flow.example.com/dotflow/");
        this.admin = this.server.CreateClient();
        this.admin.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeader, AdminKey);
        this.stranger = this.server.CreateClient(); // without any key
    }

    public async Task DisposeAsync()
    {
        await this.server.DisposeAsync();
        await this.receiver.DisposeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASystemThatGotTheAddress_AnswersTheRun_AndTheAddressIsSeenNowhereElse(bool inTheBodyOfARequest)
    {
        var seen = this.server.Listen();
        var run = await this.StartAsync("2d", ask: true, askInBody: inTheBodyOfARequest);
        await this.StateAsync(run, "Waiting");
        var address = this.received.Single();
        address.Should().StartWith("https://flow.example.com/dotflow/api/v1/signals/" + ISignalAddresses.TokenPrefix);

        var detail = await this.GetAsync($"/api/v1/executions/{run}/detail");
        var wait = detail.GetProperty("waits").EnumerateArray().Single();
        wait.GetProperty("nodeId").GetString().Should().Be("wait");
        wait.GetProperty("deadline").GetDateTimeOffset().Should().BeCloseTo(DateTimeOffset.UtcNow.AddDays(2), TimeSpan.FromMinutes(2));

        (await this.AnswerAsync(address, """{"approved":true}""")).Should().Be((HttpStatusCode.Accepted, "accepted"));

        await this.StateAsync(run, "Completed");
        var after = (await this.GetAsync($"/api/v1/executions/{run}/nodes")).EnumerateArray().Single(n => n.GetProperty("nodeId").GetString() == "after");
        after.GetProperty("inputs").GetProperty("input").GetProperty("approved").GetBoolean().Should().BeTrue();
        (await this.GetAsync($"/api/v1/executions/{run}/detail")).GetProperty("waits").ValueKind.Should().Be(JsonValueKind.Null);

        // 'again' ran in the executor that went on from the checkpoint, and sent the address once more.
        this.received.Should().Equal(address, address);
        var history = string.Concat(await Task.WhenAll(new[] { string.Empty, "/detail", "/nodes" }.Select(p => this.admin.GetStringAsync($"/api/v1/executions/{run}{p}"))));
        JsonDocument.Parse(await this.admin.GetStringAsync($"/api/v1/executions/{run}/nodes")).RootElement.EnumerateArray()
            .Single(n => n.GetProperty("nodeId").GetString() == "address").GetProperty("outputs").GetProperty("address").GetString().Should().EndWith("/signals/••••••");
        history.Should().NotContain(ISignalAddresses.TokenPrefix);
        seen.Should().NotBeEmpty().And.NotContain(s => s.Contains(ISignalAddresses.TokenPrefix), "neither logs nor events show it");
        this.server.Logged.Should().NotBeEmpty().And.NotContain(s => s.Contains(ISignalAddresses.TokenPrefix));

        (await this.AnswerAsync(address, "1")).Status.Should().Be(HttpStatusCode.Gone, "the run is over");
    }

    [Fact]
    public async Task OpeningTheAddress_AnswersNothing()
    {
        var run = await this.StartAsync("2d");
        await this.StateAsync(run, "Waiting");
        var address = this.AddressOf(run);

        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head, HttpMethod.Put, HttpMethod.Delete })
        {
            (await this.stranger.SendAsync(new HttpRequestMessage(method, address))).StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        }

        await Task.Delay(500);
        var status = await this.GetAsync($"/api/v1/executions/{run}");
        status.GetProperty("state").GetString().Should().Be("Waiting");
        status.GetProperty("nodeStates").GetProperty("wait").GetString().Should().Be("Waiting");
        (await this.stranger.GetAsync($"/api/v1/executions/{run}")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the stranger can do nothing else");
    }

    [Fact]
    public async Task ManyAnswersAtOnce_AreAllASuccess_AndOneIsUsed()
    {
        var run = await this.StartAsync("2d", slowAfter: 3000);
        await this.StateAsync(run, "Waiting");
        var address = this.AddressOf(run);

        var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(async i => (Number: i, Answer: await this.AnswerAsync(address, i.ToString()))));

        answers.Count(a => a.Answer == (HttpStatusCode.OK, "alreadyAnswered")).Should().Be(9);
        var used = answers.Single(a => a.Answer == (HttpStatusCode.Accepted, "accepted")).Number;
        await this.StateAsync(run, "Completed");
        (await this.ReceivedAsync(run)).GetInt32().Should().Be(used);
    }

    [Fact]
    public async Task AnAnswerThatIsFasterThanTheRun_IsNotLost()
    {
        var run = await this.StartAsync("2d", slowBefore: 2000);

        (await this.AnswerAsync(this.AddressOf(run), "\uFEFF\"early\"")).Status.Should().Be(HttpStatusCode.Accepted);

        await this.StateAsync(run, "Completed");
        (await this.ReceivedAsync(run)).GetString().Should().Be("early");
    }

    [Fact]
    public async Task AfterTheDeadline_TheAnswerIsTooLate_ThoughTheRunGoesOn()
    {
        var run = await this.StartAsync("0s", slowLate: 60_000);
        await this.EventuallyAsync(async () => (await this.GetAsync($"/api/v1/executions/{run}")).GetProperty("nodeStates") is var nodes
            && nodes.TryGetProperty("late", out var late) && late.GetString() == "Running");

        (await this.AnswerAsync(this.AddressOf(run), "true")).Status.Should().Be(HttpStatusCode.Gone);

        await this.admin.PostAsync($"/api/v1/executions/{run}/cancel", null);
    }

    [Fact]
    public async Task ATokenThatThisServerDidNotMake_IsNotFound()
    {
        var token = this.AddressOf(Guid.NewGuid()).Split('/').Last();
        var middle = token.Length / 2;
        var tampered = token[..middle] + (token[middle] == 'A' ? 'B' : 'A') + token[(middle + 1)..];

        foreach (var wrong in new[] { "x", ISignalAddresses.TokenPrefix, ISignalAddresses.TokenPrefix + "!!", tampered, token[ISignalAddresses.TokenPrefix.Length..], ISignalAddresses.TokenPrefix + new string('A', 5000) })
        {
            (await this.AnswerAsync("/api/v1/signals/" + wrong, "true")).Status.Should().Be(HttpStatusCode.NotFound, wrong[..Math.Min(20, wrong.Length)]);
        }

        (await this.AnswerAsync("/api/v1/signals/" + token, "true")).Status.Should().Be(HttpStatusCode.Gone, "it can be read, but there is no such run");
    }

    [Fact]
    public async Task AnAnswerThatARunCouldNotUse_IsRefused_AndABetterOneIsStillTaken()
    {
        var run = await this.StartAsync("2d");
        await this.StateAsync(run, "Waiting");
        var address = this.AddressOf(run);
        var tooDeep = new string('[', 40) + new string(']', 40);

        foreach (var bad in new[] { "yes", "{", "a=1&b=2", """{"a":1,"a":2}""", "\"a\\u0000b\"", """{"x":["\ud800"]}""", """{"\ud800":1}""", "1e999", tooDeep, "1 2" })
        {
            (await this.AnswerAsync(address, bad)).Status.Should().Be(HttpStatusCode.BadRequest, bad);
        }

        (await this.AnswerAsync(address, '"' + new string('x', WaitAnswerService.MaxAnswerBytes) + '"')).Status.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await this.GetAsync($"/api/v1/executions/{run}")).GetProperty("state").GetString().Should().Be("Waiting");

        (await this.AnswerAsync(address, string.Empty)).Status.Should().Be(HttpStatusCode.Accepted, "a system that has nothing to say can answer too");
        await this.StateAsync(run, "Completed");
        (await this.ReceivedAsync(run)).ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task AWorkflowWhoseAddressIsForSomethingElse_IsRefused()
    {
        var response = await this.admin.PostAsJsonAsync("/api/v1/workflows", Workflow("2d", address: "before"));

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync()).Should().Contain("isn't a wait of this workflow");
    }

    [Fact]
    public async Task WithoutItsOwnAddress_TheServerSaysWhatIsMissing_AndAWrongOneStopsTheStart()
    {
        await using var unset = new Factory(string.Empty);
        using var client = unset.CreateClient();
        client.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeader, AdminKey);
        var created = await client.PostAsJsonAsync("/api/v1/workflows", Workflow("2d"));
        var workflow = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var response = await client.PostAsJsonAsync($"/api/v1/workflows/{workflow}/execute/sync", new { });
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Contain("Signals:PublicUrl");

        await using var wrong = new Factory("flow.example.com");
        ((Action)(() => wrong.CreateClient())).Should().Throw<InvalidOperationException>().WithMessage("Signals:PublicUrl*");
    }

    [Fact]
    public void LiveClients_AreToldAboutWaits_OnEveryServer()
    {
        var (run, now) = (Guid.NewGuid(), DateTimeOffset.UtcNow);
        foreach (var (message, name) in new (object, string)[]
        {
            (new NodeStateChanged("wait", run, global::Workflow.Core.Models.NodeExecutionState.Running, global::Workflow.Core.Models.NodeExecutionState.Waiting, now), "NodeWaitingEvent"),
            (new ExecutionStateChanged(run, global::Workflow.Core.Models.ExecutionState.Running, global::Workflow.Core.Models.ExecutionState.Waiting, now), "ExecutionWaitingEvent"),
            (new ExecutionStateChanged(run, global::Workflow.Core.Models.ExecutionState.Waiting, global::Workflow.Core.Models.ExecutionState.Running, now), "ExecutionContinuedEvent"),
        })
        {
            var local = RealTimeClientEvent.From(message, now)!.WithWorkflow(Guid.NewGuid());
            local.Payload.GetType().Name.Should().Be(name);
            RealTimeClientEvent.From(local.ToEnvelope())!.Payload.Should().Be(local.Payload);
        }
    }

    // before → address (→ ask) → wait: received → after → again, timedOut → late
    private static object Workflow(string deadline, string address = "wait", string? receiver = null, int slowBefore = 0, int slowAfter = 0, int slowLate = 0, bool askInBody = false)
    {
        object Node(string id, string module, object properties) => new { id, moduleId = module, name = id, properties };
        object Edge(string source, string port, string target, string into = "input") => new { sourceNodeId = source, sourcePortName = port, targetNodeId = target, targetPortName = into };
        object Slow(string id, int ms) => ms > 0 ? Node(id, "builtin.delay", new { durationMs = ms }) : Node(id, "builtin.passthrough", new { });
        object Post(string id) => receiver is null
            ? Node(id, "builtin.passthrough", new { })
            : askInBody
            ? Node(id, "builtin.http.request", new { url = receiver, method = "POST", body = new { answerAt = "{{address.address}}" } })
            : Node(id, "builtin.script", new { language = "javascript", allowNetwork = true, code = $"await workflow.httpPost('{receiver}', {{ answerAt: input.input }}); return 'sent';" });
        object Get(string id) => receiver is null
            ? Node(id, "builtin.passthrough", new { })
            : Node(id, "builtin.http.request", new { url = receiver + "/?answer={{address.address}}" });
        return new
        {
            name = "signal-" + Guid.NewGuid().ToString("N"),
            version = "1.0.0",
            nodes = new[]
            {
                Node("address", "builtin.signal-address", new { @for = address }),
                Post("ask"), Slow("before", slowBefore), Node("wait", "builtin.wait", new { deadline }),
                Node("after", "builtin.passthrough", new { }), Get("again"), Slow("slow", slowAfter), Slow("late", slowLate),
            },
            connections = new[]
            {
                Edge("address", "address", "ask"), Edge("ask", receiver is null ? "output" : askInBody ? "statusCode" : "result", "before"), Edge("before", slowBefore > 0 ? "actualDurationMs" : "output", "wait"),
                Edge("wait", "received", "after"), Edge("after", "output", "again"), Edge("after", "output", "slow"), Edge("wait", "timedOut", "late"),
            },
        };
    }

    private string AddressOf(Guid run)
        => new Uri(this.server.Services.GetRequiredService<ISignalAddresses>().CreateAsync(run, "wait", null).GetAwaiter().GetResult()).AbsolutePath.Replace("/dotflow", string.Empty, StringComparison.Ordinal);

    private async Task<Guid> StartAsync(string deadline, bool ask = false, int slowBefore = 0, int slowAfter = 0, int slowLate = 0, bool askInBody = false)
    {
        var created = await this.admin.PostAsJsonAsync("/api/v1/workflows", Workflow(deadline, "wait", ask ? this.receiver.Urls.Single() : null, slowBefore, slowAfter, slowLate, askInBody));
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var workflow = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var started = await this.admin.PostAsJsonAsync($"/api/v1/workflows/{workflow}/execute", new { });
        return (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("executionId").GetGuid();
    }

    private async Task<(HttpStatusCode Status, string? Result)> AnswerAsync(string address, string body)
    {
        var path = address.StartsWith("https:", StringComparison.Ordinal) ? new Uri(address).AbsolutePath : address;
        path = path.Replace("/dotflow", string.Empty, StringComparison.Ordinal); // what the proxy in front would do
        var response = await this.stranger.PostAsync(path, new StringContent(body, Encoding.UTF8, "application/json"));
        return (response.StatusCode, response.IsSuccessStatusCode ? (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString() : null);
    }

    private async Task<JsonElement> ReceivedAsync(Guid run)
        => (await this.GetAsync($"/api/v1/executions/{run}/nodes")).EnumerateArray().Single(n => n.GetProperty("nodeId").GetString() == "wait")
            .GetProperty("outputs").GetProperty("received");

    private Task<JsonElement> GetAsync(string path) => this.admin.GetFromJsonAsync<JsonElement>(path);

    private Task StateAsync(Guid run, string state)
        => this.EventuallyAsync(async () =>
        {
            var now = (await this.GetAsync($"/api/v1/executions/{run}/detail")).GetProperty("state").GetString();
            return now == state || (now is "Failed" or "Cancelled" ? throw new InvalidOperationException(await this.admin.GetStringAsync($"/api/v1/executions/{run}/detail")) : false);
        });

    private async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 300; i++)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException("It did not happen.");
    }

    private sealed class Factory(string publicUrl) : WebApplicationFactory<Program>
    {
        public ConcurrentQueue<string> Logged { get; } = new();

        // Everything that the engine tells: its log, and what live clients and metrics listen to.
        public ConcurrentQueue<string> Listen()
        {
            var seen = new ConcurrentQueue<string>();
            var system = this.Services.GetRequiredService<ActorSystem>();
            var listener = system.ActorOf(Props.Create(() => new Listener(seen)));
            system.EventStream.Subscribe(listener, typeof(LogEvent));
            system.EventStream.Subscribe(listener, typeof(IWorkflowMessage));
            return seen;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Http:Outbound:Default:Mode", "Unrestricted"); // read before the rest
            builder.ConfigureLogging(l => l.AddProvider(new Keeper(this.Logged)));
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Persistence:Provider"] = "sqlite",
                ["Persistence:ConnectionString"] = TestSqlite.InMemory(),
                ["Signals:PublicUrl"] = publicUrl,
                ["Api:Auth:Require"] = "true",
                ["Api:Auth:ApiKeys:0:KeyHash"] = ApiKeyHasher.Hash(AdminKey),
                ["Api:Auth:ApiKeys:0:CallerId"] = "admin",
                ["Api:Auth:ApiKeys:0:Roles:0"] = AuthConstants.AdminRole,
            }));
        }
    }

    private sealed class Listener : UntypedActor
    {
        private readonly ConcurrentQueue<string> seen;

        public Listener(ConcurrentQueue<string> seen) => this.seen = seen;

        protected override void OnReceive(object message) => this.seen.Enqueue(message.ToString()!);
    }

    private sealed class Keeper(ConcurrentQueue<string> logged) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => logged.Enqueue($"{formatter(state, exception)} {exception}");

        public void Dispose()
        {
        }
    }
}
