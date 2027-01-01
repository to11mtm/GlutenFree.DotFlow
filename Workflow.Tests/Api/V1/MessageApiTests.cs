// <copyright file="MessageApiTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Api.V1;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Workflow.Tests.Persistence;
using Xunit;

/// <summary>Plan 15a, T3, end to end: signed webhooks start workflows once, and answer waiting approvals.</summary>
public sealed class MessageApiTests : IAsyncLifetime
{
    private const string Secret = "a-secret-that-is-long-enough";

    private readonly TestDatabaseFile database = new("messages");
    private WaitApiTests.Factory server = null!;
    private HttpClient admin = null!;

    public Task InitializeAsync()
    {
        this.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await this.server.DisposeAsync();
        this.database.Dispose();
    }

    [Fact]
    public async Task AMessageStartsAWorkflow_Once_HoweverOftenItComes()
    {
        var workflow = await this.CreateAsync(Started("orders", "body.event === 'created'"));

        (await this.SendAsync("orders", new { @event = "created", order = 12 }, "m-1")).Should().Be((HttpStatusCode.Accepted, "started"));

        var run = (await this.RunsAsync(workflow, 1)).Single();
        await this.StateAsync(run, "Completed");
        var (after, detail) = (await this.NodeAsync(run, "after"), await this.DetailAsync(run));
        after.GetProperty("inputs").GetProperty("input").GetProperty("order").GetInt32().Should().Be(12);
        (detail.GetProperty("triggeredBy").GetString(), detail.GetProperty("correlationId").GetString()).Should().Be(("source:orders", "m-1"));
        (await this.SendAsync("orders", new { @event = "created", order = 12 }, "m-1", ("x-delivery-time", "later"))).Should().Be((HttpStatusCode.OK, "repeated"), "other headers don't make it another message");
        (await this.SendAsync("orders", new { @event = "deleted", order = 12 }, "m-2")).Should().Be((HttpStatusCode.OK, "ignored"));
        (await this.SendAsync("orders", new { @event = "created", order = 13 }, "m-3")).Should().Be((HttpStatusCode.Accepted, "started"));
        await this.RunsAsync(workflow, 2);
        (await this.MessagesAsync("orders")).Select(m => m.GetProperty("outcome").GetString()).Should().Equal("started", "ignored", "repeated");
    }

    [Fact]
    public async Task ManyDeliveriesAtOnce_StartOneRun()
    {
        var workflow = await this.CreateAsync(Started("orders"));
        var all = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => this.SendAsync("orders", new { order = 1 }, "same")));
        all.Should().OnlyContain(a => a.Status == HttpStatusCode.Accepted || a.Status == HttpStatusCode.OK);
        await this.RunsAsync(workflow, 1);
    }

    [Fact]
    public async Task OneMessage_StartsEveryWorkflowThatListens_EachOnce()
    {
        var (first, second, limited) = (await this.CreateAsync(Started("orders")), await this.CreateAsync(Started("orders")), await this.CreateAsync(Started("limited")));
        for (var i = 0; i < 2; i++)
        {
            await this.SendAsync("orders", new { order = 1 }, "m-1");
        }

        await this.RunsAsync(first, 1);
        await this.RunsAsync(second, 1);
        (await this.SendAsync("limited", new { order = 1 }, "m-1")).Should().Be((HttpStatusCode.OK, "ignored"), "an administrator has limited it to others");
        await this.RunsAsync(limited, 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMessageAnswersAnApproval_AlsoAfterARestart(bool approved)
    {
        var workflow = await this.CreateAsync(Asks("refund"));
        var run = await this.ExecuteAsync(workflow);
        await this.StateAsync(run, "Waiting");
        await this.server.DisposeAsync();
        this.Start();

        var answer = new { reference = $"{run}/ask", decision = approved ? "APPROVED" : "DENIED", comment = "ok", by = "ann" };
        (await this.SendAsync("bank", answer, "a-1")).Should().Be((HttpStatusCode.Accepted, "answered"));

        await this.StateAsync(run, "Completed");
        var node = (await this.NodeAsync(run, "ask")).GetProperty("outputs");
        var got = node.GetProperty(approved ? "approved" : "rejected");
        (got.GetProperty("approved").GetBoolean(), got.GetProperty("comment").GetString(), got.GetProperty("by").GetString()).Should().Be((approved, "ok", "ann"));
        node.GetProperty("answeredBy").GetProperty("way").GetString().Should().Be("source:bank");
        (await this.SendAsync("bank", answer, "a-1")).Should().Be((HttpStatusCode.OK, "repeated"));
        (await this.SendAsync("bank", answer, "a-2")).Should().Be((HttpStatusCode.OK, "tooLate"), "the run is over");
        (await this.MessagesAsync("bank", setAside: true)).Should().BeEmpty();
    }

    [Fact]
    public async Task WhatNobodyUnderstands_IsSetAside_AndCanBeTriedAgain()
    {
        var run = await this.ExecuteAsync(await this.CreateAsync(Asks("refund", "order 7")));
        await this.StateAsync(run, "Waiting");
        foreach (var (body, why) in new (object, string)[]
        {
            (new { decision = "APPROVED" }, "no reference"),
            (new { reference = "order 8", decision = "APPROVED" }, "Nobody waits for the reference 'order 8'"),
            (new { reference = "order 7", decision = "PERHAPS" }, "neither a yes nor a no"),
            (new { reference = new { x = 1 }, decision = "APPROVED" }, "no reference"),
        })
        {
            (await this.SendAsync("bank", body, null)).Should().Be((HttpStatusCode.Accepted, "setAside"));
            (await this.MessagesAsync("bank", setAside: true))[0].GetProperty("detail").GetString().Should().Contain(why);
        }

        (await this.SourceAsync("bank")).GetProperty("setAside").GetInt32().Should().Be(4);
        await this.StateAsync(run, "Waiting");

        // The rule was wrong: PERHAPS is a no.
        (await this.admin.PutAsJsonAsync("/api/v1/wait-types/refund?confirm=true", RefundType("body.decision !== 'APPROVED'"))).StatusCode.Should().Be(HttpStatusCode.OK);
        var perhaps = (await this.MessagesAsync("bank", setAside: true)).Single(m => m.GetProperty("detail").GetString()!.Contains("neither", StringComparison.Ordinal));
        var retried = await this.admin.PostAsync($"/api/v1/message-sources/bank/messages/{perhaps.GetProperty("id").GetGuid()}/retry", null);

        (await retried.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString().Should().Be("answered");
        await this.StateAsync(run, "Completed");
        (await this.SourceAsync("bank")).GetProperty("setAside").GetInt32().Should().Be(3);
        var left = (await this.MessagesAsync("bank", setAside: true))[0].GetProperty("id").GetGuid();
        (await this.admin.DeleteAsync($"/api/v1/message-sources/bank/messages/{left}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await this.SourceAsync("bank")).GetProperty("setAside").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task OneThatIsAStartAndAnAnswer_DoesNeither()
    {
        var run = await this.ExecuteAsync(await this.CreateAsync(Asks("refund")));
        await this.StateAsync(run, "Waiting");
        var workflow = await this.CreateAsync(Started("bank"));

        (await this.SendAsync("bank", new { reference = $"{run}/ask", decision = "APPROVED" }, "x")).Should().Be((HttpStatusCode.Accepted, "setAside"));

        (await this.MessagesAsync("bank"))[0].GetProperty("detail").GetString().Should().Contain("'only if'");
        await this.RunsAsync(workflow, 0);
        await this.StateAsync(run, "Waiting");
    }

    [Fact]
    public async Task RequestsAndAnswers_CanShareASource()
    {
        var workflow = await this.CreateAsync(Workflow(
            new[] { Node("m", "builtin.message", new { source = "bank", onlyIf = "body.kind === 'request'" }), Node("ask", "builtin.approval", new { type = "refund", question = "Refund {{m.body.amount}}?", deadline = "3d" }) },
            new[] { Edge("m", "body", "ask") }));
        (await this.SendAsync("bank", new { kind = "request", amount = 120 }, "r-1")).Should().Be((HttpStatusCode.Accepted, "started"));
        var run = (await this.RunsAsync(workflow, 1)).Single();
        await this.StateAsync(run, "Waiting");
        (await this.SendAsync("bank", new { decision = "APPROVED" }, "a-0")).Should().Be((HttpStatusCode.Accepted, "setAside"), "an answer that lost its reference is noticed");

        (await this.SendAsync("bank", new { reference = $"{run}/ask", decision = "APPROVED" }, "a-1")).Should().Be((HttpStatusCode.Accepted, "answered"));

        await this.StateAsync(run, "Completed");
        await this.RunsAsync(workflow, 1);
    }

    [Fact]
    public async Task AMistakeInARule_DoesNotMakeMessagesDisappear()
    {
        await this.CreateAsync(Started("orders", "body.order.total > 5"));
        (await this.SendAsync("orders", new { nothing = 1 }, "m")).Should().Be((HttpStatusCode.Accepted, "setAside"));
        (await this.MessagesAsync("orders"))[0].GetProperty("detail").GetString().Should().Contain("can't be checked");
        (await this.SendAsync("orders", new { order = new { total = 6 } }, "n")).Should().Be((HttpStatusCode.Accepted, "started"));
    }

    [Fact]
    public async Task OnlySignedMessagesAreTaken_AndWhatProvesThemIsNotKept()
    {
        await this.CreateAsync(Started("orders"));
        var body = """{"order":1}""";
        foreach (var (name, value) in new[] { ("x-signature", "00"), ("x-signature", Sign(body, "another-secret-entirely")), ("x-other", "1"), ("x-signature", Sign(body + " ", Secret)) })
        {
            (await this.PostAsync("orders", body, (name, value))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        (await this.PostAsync("off", body, ("x-signature", Sign(body, Secret)))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await this.PostAsync("nothing", body, ("x-signature", Sign(body, Secret)))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await this.PostAsync("keyed", body, ("authorization", "Bearer wrong"))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await this.PostAsync("keyed", body, ("authorization", "Bearer " + Secret), ("x-note", "seen"))).StatusCode.Should().Be(HttpStatusCode.OK);
        var large = new string('x', (1024 * 1024) + 1);
        (await this.PostAsync("orders", large, ("x-signature", Sign(large, Secret)))).StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);

        (await this.MessagesAsync("orders")).Should().BeEmpty();
        var headers = (await this.MessagesAsync("keyed")).Single().GetProperty("headers").ToString();
        headers.Should().Contain("seen").And.NotContain("authorization").And.NotContain(Secret);
    }

    [Fact]
    public async Task AGitHubDelivery_IsKnownByItsId()
    {
        var workflow = await this.CreateAsync(Started("github", "headers['x-github-event'] === 'push'"));
        var body = """{"ref":"main"}""";
        for (var i = 0; i < 2; i++)
        {
            await this.PostAsync("github", body, ("X-Hub-Signature-256", "sha256=" + Sign(body, Secret)), ("X-GitHub-Event", "push"), ("X-GitHub-Delivery", "d-1"));
        }

        await this.RunsAsync(workflow, 1);
    }

    [Fact]
    public async Task TryingAMessage_SaysWhatItWouldDo_AndDoesNothing()
    {
        var started = await this.CreateAsync(Started("bank", "body.kind === 'order'"));
        var run = await this.ExecuteAsync(await this.CreateAsync(Asks("refund")));
        await this.StateAsync(run, "Waiting");

        var answer = await this.TryAsync("bank", new { reference = $"{run}/ask", decision = "DENIED" });
        var order = await this.TryAsync("bank", new { kind = "order" });

        var (start, reply) = (answer.GetProperty("rules")[0], answer.GetProperty("rules")[1]);
        (start.GetProperty("kind").GetString(), start.GetProperty("target").GetString(), start.GetProperty("fits").GetBoolean()).Should().Be(("start", started.ToString(), false));
        (reply.GetProperty("target").GetString(), reply.GetProperty("fits").GetBoolean(), reply.GetProperty("executionId").GetGuid(), reply.GetProperty("approved").GetBoolean()).Should().Be(("refund", true, run, false));
        answer.GetProperty("problem").ValueKind.Should().Be(JsonValueKind.Null);
        order.GetProperty("rules")[0].GetProperty("fits").GetBoolean().Should().BeTrue();
        (order.GetProperty("problem").ValueKind, order.GetProperty("rules")[1].GetProperty("fits").GetBoolean()).Should().Be((JsonValueKind.Null, false), "without a reference it is no answer");
        await this.RunsAsync(started, 0);
        await this.StateAsync(run, "Waiting");
        (await this.MessagesAsync("bank")).Should().BeEmpty();
    }

    [Fact]
    public async Task Sources_AreForAdministrators_KeepTheirSecret_AndWarnWhoUsesThem()
    {
        object Source(bool enabled = true, string? secret = null) => new { signature = "hmac-sha256", secret, enabled };
        (await this.server.As("vic").PutAsJsonAsync("/api/v1/message-sources/mine", Source(secret: Secret))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await this.server.As("vic").GetAsync("/api/v1/message-sources/orders/messages")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await this.server.CreateClient().GetAsync("/api/v1/message-sources")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        foreach (var wrong in new object[] { Source(), Source(secret: "short"), new { secret = Secret }, new { signature = "none", secret = Secret }, new { kind = "pigeon", signature = "key", secret = Secret } })
        {
            (await this.admin.PutAsJsonAsync("/api/v1/message-sources/mine", wrong)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        var saved = await this.admin.PutAsJsonAsync("/api/v1/message-sources/mine", Source(secret: Secret));
        var text = await saved.Content.ReadAsStringAsync();
        saved.StatusCode.Should().Be(HttpStatusCode.OK, text);
        text.Should().NotContain(Secret);
        JsonElement.Parse(text).GetProperty("address").GetString().Should().Be("https://flow.example.com/messages/mine");
        var workflow = await this.CreateAsync(Started("mine"));
        (await this.admin.PutAsJsonAsync("/api/v1/message-sources/mine", Source())).StatusCode.Should().Be(HttpStatusCode.OK, "without a secret the old one stays");
        (await this.SendAsync("mine", new { }, "1")).Status.Should().Be(HttpStatusCode.Accepted);

        var refused = await this.admin.PutAsJsonAsync("/api/v1/message-sources/mine", Source(enabled: false));
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("usedBy").GetArrayLength().Should().Be(1);
        (await this.admin.DeleteAsync("/api/v1/message-sources/mine")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await this.admin.DeleteAsync("/api/v1/message-sources/mine?confirm=true")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await this.admin.PutAsJsonAsync("/api/v1/message-sources/orders", Source(secret: Secret))).StatusCode.Should().Be(HttpStatusCode.Conflict, "it is in the settings");
        var audit = await this.admin.GetStringAsync("/api/v1/audit?targetType=message-source");
        audit.Should().Contain("message-source.save").And.Contain("message-source.delete").And.NotContain(Secret);
        await this.RunsAsync(workflow, 1);
    }

    [Fact]
    public async Task AWorkflowWhoseSourceIsMissing_IsSaved_WithAWarning_AndTwoMessageStepsAreNot()
    {
        var missing = await this.admin.PostAsJsonAsync("/api/v1/workflows", Started("nowhere"));
        missing.StatusCode.Should().Be(HttpStatusCode.Created);
        (await missing.Content.ReadAsStringAsync()).Should().Contain("no message source 'nowhere'");
        var two = Workflow(new[] { Node("m", "builtin.message", new { source = "orders" }), Node("n", "builtin.message", new { source = "orders" }) }, Array.Empty<object>());
        (await (await this.admin.PostAsJsonAsync("/api/v1/workflows", two)).Content.ReadAsStringAsync()).Should().Contain("second step that receives messages");
    }

    [Fact]
    public async Task StartedByHand_ItUsesTheSample()
    {
        var workflow = await this.CreateAsync(Workflow(
            new[] { Node("m", "builtin.message", new { source = "orders", sample = new { order = 99 } }), Node("after", "builtin.passthrough", new { }) }, new[] { Edge("m", "body", "after") }));
        var run = await this.ExecuteAsync(workflow);
        await this.StateAsync(run, "Completed");
        (await this.NodeAsync(run, "after")).GetProperty("inputs").GetProperty("input").GetProperty("order").GetInt32().Should().Be(99);
    }

    [Theory]
    [InlineData("""{ "answers": [{ "source": "bank" }] }""", "where the reference is")]
    [InlineData("""{ "answers": [{ "source": "bank", "referenceFrom": "body.r", "yesIf": "true" }] }""", "both")]
    [InlineData("""{ "answers": [{ "source": "bank", "referenceFrom": "body.r" }, { "source": "bank", "referenceFrom": "body.x" }] }""", "there twice")]
    [InlineData("""{ "ways": ["source:bank"] }""", "not a way")]
    public async Task AnAnswerRuleThatCannotWork_IsRefused(string rules, string why)
    {
        var refused = await this.admin.PutAsJsonAsync("/api/v1/wait-types/other", JsonElement.Parse(rules));
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).Should().Contain(why);
    }

    [Fact]
    public async Task ATypeThatWasRead_CanBeSavedAgain()
    {
        var type = (await this.admin.GetFromJsonAsync<JsonElement>("/api/v1/wait-types")).EnumerateArray().Single(t => t.GetProperty("id").GetString() == "refund");
        type.GetProperty("ways").EnumerateArray().Select(w => w.GetString()).Should().Equal("address", "api", "source:bank");
        (await this.admin.PutAsJsonAsync("/api/v1/wait-types/refund", type)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static object RefundType(string noIf = "body.decision === 'DENIED'") => new
    {
        answers = new[] { new { source = "bank", referenceFrom = "body.reference", yesIf = "body.decision === 'APPROVED'", noIf } },
    };

    private static object Node(string id, string module, object properties) => new { id, moduleId = module, name = id, properties };

    private static object Edge(string source, string port, string target) => new { sourceNodeId = source, sourcePortName = port, targetNodeId = target, targetPortName = "input" };

    private static object Workflow(object[] nodes, object[] connections) => new { name = "messages-" + Guid.NewGuid().ToString("N"), version = "1.0.0", nodes, connections };

    private static object Started(string source, string? onlyIf = null) => Workflow(
        new[] { Node("m", "builtin.message", new { source, onlyIf }), Node("after", "builtin.passthrough", new { }) }, new[] { Edge("m", "body", "after") });

    private static object Asks(string type, string? reference = null) => Workflow(
        new[]
        {
            Node("ask", "builtin.approval", reference is null ? new { type, question = "Refund?", deadline = "3d" } : new { type, question = "Refund?", deadline = "3d", reference }),
            Node("yes", "builtin.passthrough", new { }),
        },
        new[] { Edge("ask", "approved", "yes") });

    private static string Sign(string body, string secret)
        => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body))).ToLowerInvariant();

    private void Start()
    {
        var settings = new Dictionary<string, string?>
        {
            ["Persistence:ConnectionString"] = this.database.ConnectionString,
            ["Messages:Sources:limited:Workflows:0"] = Guid.NewGuid().ToString(),
            ["Messages:Sources:off:Enabled"] = "false",
        };
        foreach (var (name, signature) in new[] { ("orders", "hmac-sha256"), ("bank", "hmac-sha256"), ("limited", "hmac-sha256"), ("off", "hmac-sha256"), ("github", "github"), ("keyed", "key") })
        {
            settings[$"Messages:Sources:{name}:Signature"] = signature;
            settings[$"Messages:Sources:{name}:Secret"] = Secret;
        }

        this.server = new WaitApiTests.Factory(settings);
        this.admin = this.server.As("root");
        this.admin.PutAsJsonAsync("/api/v1/wait-types/refund?confirm=true", RefundType()).GetAwaiter().GetResult().StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<HttpResponseMessage> PostAsync(string source, string body, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/messages/" + source) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return await this.server.CreateClient().SendAsync(request);
    }

    private async Task<(HttpStatusCode Status, string? Outcome)> SendAsync(string source, object message, string? id, params (string Name, string Value)[] more)
    {
        var body = JsonSerializer.Serialize(message);
        var headers = more.Append(("X-Signature", Sign(body, Secret)));
        var response = await this.PostAsync(source, body, (id is null ? headers : headers.Append(("X-Message-Id", id))).ToArray());
        var said = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (response.StatusCode, response.IsSuccessStatusCode ? said.GetProperty("status").GetString() : said.ToString());
    }

    private async Task<JsonElement> TryAsync(string source, object body)
        => await (await this.admin.PostAsJsonAsync($"/api/v1/message-sources/{source}/try", new { body })).Content.ReadFromJsonAsync<JsonElement>();

    private async Task<List<JsonElement>> MessagesAsync(string source, bool setAside = false)
        => (await this.admin.GetFromJsonAsync<JsonElement>($"/api/v1/message-sources/{source}/messages?setAside={setAside}")).GetProperty("items").EnumerateArray().ToList();

    private async Task<JsonElement> SourceAsync(string id)
        => (await this.admin.GetFromJsonAsync<JsonElement>("/api/v1/message-sources")).EnumerateArray().Single(s => s.GetProperty("id").GetString() == id);

    private async Task<Guid> CreateAsync(object workflow)
    {
        var created = await this.admin.PostAsJsonAsync("/api/v1/workflows", workflow);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task<Guid> ExecuteAsync(Guid workflow)
        => (await (await this.admin.PostAsJsonAsync($"/api/v1/workflows/{workflow}/execute", new { })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("executionId").GetGuid();

    private async Task<List<Guid>> RunsAsync(Guid workflow, int expected)
    {
        var runs = (await this.admin.GetFromJsonAsync<JsonElement>($"/api/v1/executions?workflowId={workflow}")).GetProperty("items").EnumerateArray().Select(r => r.GetProperty("executionId").GetGuid()).ToList();
        runs.Should().HaveCount(expected);
        return runs;
    }

    private Task<JsonElement> DetailAsync(Guid run) => this.admin.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{run}/detail");

    private async Task<JsonElement> NodeAsync(Guid run, string node)
        => (await this.admin.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{run}/nodes")).EnumerateArray().Single(n => n.GetProperty("nodeId").GetString() == node);

    private async Task StateAsync(Guid run, string state)
    {
        for (var i = 0; i < 300; i++)
        {
            var detail = await this.DetailAsync(run);
            var now = detail.GetProperty("state").GetString();
            if (now == state)
            {
                return;
            }

            if (now == "Failed")
            {
                throw new InvalidOperationException(detail.ToString());
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"The run is not {state}.");
    }
}
