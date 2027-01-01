// <copyright file="WaitApiTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Api.V1;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Api.Auth;
using Workflow.Modules.Abstractions;
using Workflow.Tests.Persistence;
using Xunit;

/// <summary>Plan 15, T1, end to end: listing and answering waits, and the types that say who may.</summary>
public sealed class WaitApiTests : IAsyncLifetime
{
    private static readonly Dictionary<string, string[]> Keys = new()
    {
        ["root"] = new[] { "Admin" },
        ["rita"] = new[] { "Responder" },
        ["ann"] = new[] { "RefundApprover" },
        ["vic"] = new[] { "Viewer" },
        ["portal"] = new[] { "RefundApprover", "Delegate" },
    };

    private Factory server = null!;
    private HttpClient admin = null!;

    public Task InitializeAsync()
    {
        this.server = new Factory(new()
        {
            ["Waits:Types:payment:DisplayName"] = "Payment",
            ["Waits:Types:payment:Callers:0"] = "shop",
        });
        this.admin = this.server.As("root");
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await this.server.DisposeAsync();

    [Fact]
    public async Task OnlyThoseWhomTheTypeNames_SeeAndAnswerAWait_AndHistorySaysWho()
    {
        await this.SaveTypeAsync("refund-approval", new { roles = new[] { "RefundApprover" } });
        var run = await this.StartAsync(this.admin, "refund-approval", address: false);
        await this.WaitingAsync(this.admin, run);

        (await ListAsync(this.server.As("rita"))).Should().BeEmpty();
        var seenByReader = (await ListAsync(this.server.As("vic"))).Single();
        (seenByReader.GetProperty("mayAnswer").GetBoolean(), seenByReader.GetProperty("reason").GetString())
            .Should().Be((false, "The wait type 'refund-approval' doesn't allow you to answer."));
        var wait = (await ListAsync(this.server.As("ann"))).Single();
        (wait.GetProperty("executionId").GetGuid(), wait.GetProperty("nodeId").GetString(), wait.GetProperty("type").GetString(), wait.GetProperty("mayAnswer").GetBoolean())
            .Should().Be((run, "wait", "refund-approval", true));
        foreach (var other in new[] { "root", "rita", "vic" })
        {
            var refused = await AnswerAsync(this.server.As(other), run, new { answer = "no" });
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, other);
        }

        (await AnswerAsync(this.server.CreateClient(), run, new { answer = "no" })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await AnswerAsync(this.server.As("ann"), run, new { answer = new { approved = true } })).StatusCode.Should().Be(HttpStatusCode.Accepted);

        await this.CompletedAsync(this.admin, run);
        var outputs = await this.OutputsAsync(this.admin, run);
        outputs.GetProperty("received").GetProperty("approved").GetBoolean().Should().BeTrue();
        outputs.GetProperty("answeredBy").ToString().Should().Be("""{"way":"api","caller":"ann","verified":true}""");
        (await ListAsync(this.admin)).Should().BeEmpty();
        (await AnswerAsync(this.server.As("ann"), run, new { answer = "late" })).StatusCode.Should().Be(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task AWaitWithoutAType_IsForRespondersAndAdmins_WhoCanDoNothingElseWithIt()
    {
        var run = await this.StartAsync(this.admin, null);
        await this.WaitingAsync(this.admin, run);
        var rita = this.server.As("rita");

        (await AnswerAsync(this.server.As("ann"), run, new { answer = 1 })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ListAsync(this.server.As("ann"))).Should().BeEmpty();
        (await ListAsync(rita)).Should().ContainSingle();
        var workflow = (await this.admin.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{run}/detail")).GetProperty("workflowId").GetGuid();
        foreach (var request in new[]
        {
            new HttpRequestMessage(HttpMethod.Get, $"/api/v1/executions/{run}"),
            new HttpRequestMessage(HttpMethod.Get, "/api/v1/workflows"),
            new HttpRequestMessage(HttpMethod.Post, $"/api/v1/workflows/{workflow}/execute") { Content = JsonContent.Create(new { }) },
            new HttpRequestMessage(HttpMethod.Post, $"/api/v1/executions/{run}/cancel"),
            new HttpRequestMessage(HttpMethod.Post, "/api/v1/workflows") { Content = JsonContent.Create(Workflow(null, false, 0)) },
            new HttpRequestMessage(HttpMethod.Get, "/api/v1/wait-types"),
            new HttpRequestMessage(HttpMethod.Put, "/api/v1/wait-types/mine") { Content = JsonContent.Create(new { }) },
            new HttpRequestMessage(HttpMethod.Delete, "/api/v1/wait-types/mine"),
        })
        {
            (await rita.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.Forbidden, request.RequestUri!.ToString());
        }

        (await AnswerAsync(rita, run, new { answer = 1 })).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await this.CompletedAsync(this.admin, run);
    }

    [Fact]
    public async Task ARunThatWaitsBesideAWorkingBranch_IsListed_AndCanBeAnswered()
    {
        var run = await this.StartAsync(this.admin, null, besideMs: 60_000);

        await this.WaitingAsync(this.admin, run);

        var detail = await this.admin.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{run}/detail");
        detail.GetProperty("state").GetString().Should().Be("Running");
        detail.GetProperty("waits").EnumerateArray().Single().GetProperty("mayAnswer").GetBoolean().Should().BeTrue();
        (await AnswerAsync(this.admin, run, new { answer = 1 })).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await EventuallyAsync(async () => (await ListAsync(this.admin)).Count == 0);
        await this.admin.PostAsync($"/api/v1/executions/{run}/cancel", null);
    }

    [Fact]
    public async Task ForWhomSomebodyAnswers_NeedsTheRoleDelegate_AndGivesNoRights()
    {
        await this.SaveTypeAsync("refund-approval", new { roles = new[] { "RefundApprover" } });
        var run = await this.StartAsync(this.admin, "refund-approval", address: false);
        await this.WaitingAsync(this.admin, run);

        (await AnswerAsync(this.server.As("ann"), run, new { answer = 1, onBehalfOf = "ben" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await AnswerAsync(this.server.As("portal"), run, new { answer = 1, onBehalfOf = " " })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AnswerAsync(this.server.As("portal"), run, new { answer = 1, onBehalfOf = "ben" })).StatusCode.Should().Be(HttpStatusCode.Accepted);

        await this.CompletedAsync(this.admin, run);
        (await this.OutputsAsync(this.admin, run)).GetProperty("answeredBy").ToString()
            .Should().Be("""{"way":"api","caller":"portal","verified":true,"onBehalfOf":"ben"}""");
    }

    [Fact]
    public async Task ABodyThatIsNotAnAnswer_IsRefused_AndTheWaitStaysOpen()
    {
        var run = await this.StartAsync(this.admin, null);
        await this.WaitingAsync(this.admin, run);
        var deep = new string('[', 33) + new string(']', 33);
        foreach (var bad in new[]
        {
            "", "true", "{}", """{"approved":true}""", """{"answer":1,"onBehalfof":"x"}""", """{"answer":1,"answer":2}""", """{"answer":{"a":1,"a":2}}""",
            """{"answer":"\u0000"}""", """{"answer":1e999}""", $$"""{"answer":{{deep}}}""", """{"answer":1,"onBehalfOf":5}""",
        })
        {
            (await PostAsync(this.admin, run, bad)).StatusCode.Should().Be(HttpStatusCode.BadRequest, bad);
        }

        (await PostAsync(this.admin, run, $$"""{"answer":"{{new string('x', 1024 * 1024)}}"}""")).StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await AnswerAsync(this.admin, run, new { answer = 1 }, "before")).StatusCode.Should().Be(HttpStatusCode.NotFound, "it doesn't wait there");
        (await AnswerAsync(this.admin, Guid.NewGuid(), new { answer = 1 })).StatusCode.Should().Be(HttpStatusCode.Gone);

        (await PostAsync(this.admin, run, $$"""{"answer":{{deep[1..^1]}}}""")).StatusCode.Should().Be(HttpStatusCode.Accepted, "32 levels, as at the address");
    }

    [Fact]
    public async Task AnAddressMadeBeforeTheWait_IsCheckedAgainstItsType_EvenIfTheAnswerIsFaster()
    {
        await this.SaveTypeAsync("open-approval", new { roles = new[] { "RefundApprover" }, ways = new[] { "address", "api" } });
        var run = await this.StartAsync(this.admin, "open-approval", beforeMs: 3000);
        await EventuallyAsync(async () => (await this.TypeAsync("open-approval")).GetProperty("openWaits").GetInt32() == 1);
        var address = this.AddressOf(run);
        (await ListAsync(this.admin)).Should().BeEmpty("the run isn't there yet");
        await this.SaveTypeAsync("open-approval", new { roles = new[] { "RefundApprover" }, ways = new[] { "api" } }, confirm: true);

        var refused = await this.server.CreateClient().PostAsync(address, JsonContent.Create("no"));

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("can't be answered at an address");
        await this.SaveTypeAsync("open-approval", new { roles = new[] { "RefundApprover" }, ways = new[] { "address" } }, confirm: true);
        (await AnswerAsync(this.server.As("ann"), run, new { answer = "no" })).StatusCode.Should().Be(HttpStatusCode.Forbidden, "only the address counts now");
        (await this.server.CreateClient().PostAsync(address, JsonContent.Create("yes"))).StatusCode.Should().Be(HttpStatusCode.Accepted);

        await this.CompletedAsync(this.admin, run);
        var outputs = await this.OutputsAsync(this.admin, run);
        (outputs.GetProperty("received").GetString(), outputs.GetProperty("answeredBy").ToString()).Should().Be(("yes", """{"way":"address"}"""));
    }

    [Fact]
    public async Task AWorkflowThatDoesNotFitTheTypes_IsRefusedWhenSaved_OrWhenItRuns()
    {
        await this.SaveTypeAsync("refund-approval", new { roles = new[] { "RefundApprover" } });
        var refused = await this.admin.PostAsJsonAsync("/api/v1/workflows", Workflow("refund-approval", true, 0));
        refused.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("can't be answered at an address");
        var checkedOnly = await (await this.admin.PostAsJsonAsync("/api/v1/workflows/validate", Workflow("refund-approval", true, 0))).Content.ReadFromJsonAsync<JsonElement>();
        checkedOnly.GetProperty("valid").GetBoolean().Should().BeFalse();

        var saved = await this.admin.PostAsJsonAsync("/api/v1/workflows", Workflow("refund-aproval", false, 0));
        saved.StatusCode.Should().Be(HttpStatusCode.Created, "somebody can add the type later");
        var workflow = await saved.Content.ReadFromJsonAsync<JsonElement>();
        workflow.GetProperty("warnings").ToString().Should().Contain("has no such type");
        var id = workflow.GetProperty("id").GetGuid();
        var run = await this.admin.PostAsJsonAsync($"/api/v1/workflows/{id}/execute/sync", new { });
        (await run.Content.ReadAsStringAsync()).Should().Contain("has no such type");
        await this.SaveTypeAsync("refund-aproval", new { });
        (await this.admin.PostAsJsonAsync($"/api/v1/workflows/{id}/execute", new { })).StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task ChangingOrDeletingAType_ThatOpenWaitsUse_NeedsAConfirmation_AndIsInTheAuditLog()
    {
        await this.SaveTypeAsync("refund-approval", new { roles = new[] { "RefundApprover" } });
        var run = await this.StartAsync(this.admin, "refund-approval", address: false);
        await this.WaitingAsync(this.admin, run);

        var change = await this.admin.PutAsJsonAsync("/api/v1/wait-types/refund-approval", new { roles = new[] { "Boss" } });
        change.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await change.Content.ReadFromJsonAsync<JsonElement>();
        (problem.GetProperty("needsConfirmation").GetBoolean(), problem.GetProperty("openWaits").GetInt32()).Should().Be((true, 1));
        (await this.admin.DeleteAsync("/api/v1/wait-types/refund-approval")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ListAsync(this.server.As("ann"))).Should().ContainSingle("nothing has changed");
        await this.SaveTypeAsync("refund-approval", new { displayName = "Refunds", roles = new[] { "RefundApprover" } });

        await this.SaveTypeAsync("refund-approval", new { roles = new[] { "Boss" } }, confirm: true);
        (await AnswerAsync(this.server.As("ann"), run, new { answer = 1 })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await this.admin.DeleteAsync("/api/v1/wait-types/refund-approval?confirm=true")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await this.admin.DeleteAsync("/api/v1/wait-types/refund-approval?confirm=true")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await (await AnswerAsync(this.admin, run, new { answer = 1 })).Content.ReadAsStringAsync()).Should().Contain("no wait type 'refund-approval' any more");

        var log = (await this.admin.GetFromJsonAsync<JsonElement>("/api/v1/audit?targetType=wait-type&actor=root")).GetProperty("items").EnumerateArray().ToList();
        log.Select(r => r.GetProperty("action").GetString()).Should().Equal("wait-type.delete", "wait-type.save", "wait-type.save", "wait-type.save");
        log[1].GetProperty("details").ToString().Should().Contain("role RefundApprover").And.Contain("role Boss").And.Contain("refund-approval");
        log.Select(r => r.GetProperty("targetId").GetGuid()).Distinct().Should().ContainSingle("they are about one type");
    }

    [Fact]
    public async Task ATypeOfTheSettings_IsLocked()
    {
        var type = await this.TypeAsync("payment");
        type.ToString().Should().Be("""{"id":"payment","displayName":"Payment","roles":[],"callers":["shop"],"ways":["api"],"locked":true,"openWaits":0,"replaces":false,"answers":[]}""");
        (await this.admin.PutAsJsonAsync("/api/v1/wait-types/payment", new { })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await this.admin.DeleteAsync("/api/v1/wait-types/payment?confirm=true")).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Theory]
    [InlineData("a b", "{}")]
    [InlineData("-a", "{}")]
    [InlineData("a", """{"ways":[]}""")]
    [InlineData("a", """{"ways":["webhook"]}""")]
    [InlineData("a", """{"roles":[""]}""")]
    [InlineData("a", """{"callers":[" ann"]}""")]
    public async Task ATypeThatCannotWork_IsRefused(string id, string rules)
        => (await this.admin.PutAsync($"/api/v1/wait-types/{Uri.EscapeDataString(id)}", new StringContent(rules, Encoding.UTF8, "application/json")))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

    [Fact]
    public async Task WhereNobodySignsIn_ATypeThatNamesSomebody_CannotBeAnswered_AndTheReplySaysWhy()
    {
        await using var open = new Factory(new() { ["Api:Auth:Require"] = "false" });
        var anybody = open.CreateClient();
        anybody.DefaultRequestHeaders.Add("X-Caller-Id", "ann");
        (await anybody.PutAsJsonAsync("/api/v1/wait-types/refund-approval", new { callers = new[] { "ann" } })).EnsureSuccessStatusCode();
        var named = await this.StartAsync(anybody, "refund-approval", address: false);
        var free = await this.StartAsync(anybody, null);
        await this.WaitingAsync(anybody, named);
        await this.WaitingAsync(anybody, free);

        foreach (var client in new[] { anybody, open.As("ann") })
        {
            var refused = await AnswerAsync(client, named, new { answer = 1 });
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await refused.Content.ReadAsStringAsync()).Should().Contain("Api:Auth:Require");
        }

        (await AnswerAsync(anybody, free, new { answer = 1 })).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await this.CompletedAsync(anybody, free);
        (await this.OutputsAsync(anybody, free)).GetProperty("answeredBy").ToString().Should().Be("""{"way":"api","caller":"ann","verified":false}""");
    }

    [Fact]
    public async Task TheSettings_AreWrittenAtTheStart_AndWhatIsNoLongerInThemIsDeleted()
    {
        using var file = new TestDatabaseFile("types");
        async Task<string> StartWithAsync(Dictionary<string, string?> settings, Func<HttpClient, Task>? change = null)
        {
            settings["Persistence:ConnectionString"] = file.ConnectionString;
            await using var factory = new Factory(settings);
            var client = factory.As("root");
            await (change?.Invoke(client) ?? Task.CompletedTask);
            var types = (await client.GetFromJsonAsync<JsonElement>("/api/v1/wait-types")).EnumerateArray();
            var log = (await client.GetFromJsonAsync<JsonElement>("/api/v1/audit?targetType=wait-type&pageSize=100")).GetProperty("totalCount").GetInt32();
            return string.Join(" ", types.Select(t => $"{t.GetProperty("id").GetString()}:{t.GetProperty("roles")}:{t.GetProperty("locked").GetBoolean()}")) + $" log {log}";
        }

        (await StartWithAsync(new() { ["Waits:Types:a:Roles:0"] = "x" }, c => c.PutAsJsonAsync("/api/v1/wait-types/b", new { roles = new[] { "saved" } })))
            .Should().Be("""a:["x"]:True b:["saved"]:False log 2""");
        (await StartWithAsync(new() { ["Waits:Types:a:Roles:0"] = "x" })).Should().Be("""a:["x"]:True b:["saved"]:False log 2""", "nothing has changed");
        (await StartWithAsync(new() { ["Waits:Types:b:Roles:0"] = "configured" })).Should().Be("""b:["configured"]:True log 4""", "the settings win");
        (await StartWithAsync(new())).Should().Be(" log 5");
    }

    [Fact]
    public async Task ATypeInTheSettingsThatCannotWork_StopsTheStart()
    {
        await using var wrong = new Factory(new() { ["Waits:Types:a:Ways:0"] = "pigeon" });
        ((Action)(() => wrong.CreateClient())).Should().Throw<InvalidOperationException>().WithMessage("Waits:Types:a: 'pigeon' is not a way*");
    }

    // address? → before → wait → after, and maybe something beside it
    private static object Workflow(string? type, bool address, int beforeMs, int besideMs = 0)
    {
        object Node(string id, string module, object properties) => new { id, moduleId = module, name = id, properties };
        object Edge(string source, string port, string target) => new { sourceNodeId = source, sourcePortName = port, targetNodeId = target, targetPortName = "input" };
        var nodes = new List<object>
        {
            address ? Node("address", "builtin.signal-address", new { @for = "wait" }) : Node("address", "builtin.passthrough", new { }),
            Node("before", "builtin.delay", new { durationMs = Math.Max(1, beforeMs) }),
            Node("wait", "builtin.wait", type is null ? new { deadline = "2d" } : new { deadline = "2d", type }),
            Node("after", "builtin.passthrough", new { }),
        };
        if (besideMs > 0)
        {
            nodes.Add(Node("beside", "builtin.delay", new { durationMs = besideMs }));
        }

        return new
        {
            name = "wait-" + Guid.NewGuid().ToString("N"),
            version = "1.0.0",
            nodes,
            connections = new[] { Edge("address", address ? "address" : "output", "before"), Edge("before", "actualDurationMs", "wait"), Edge("wait", "received", "after") },
        };
    }

    private static async Task<List<JsonElement>> ListAsync(HttpClient client)
        => (await client.GetFromJsonAsync<JsonElement>("/api/v1/waits")).GetProperty("items").EnumerateArray().ToList();

    private static Task<HttpResponseMessage> AnswerAsync(HttpClient client, Guid run, object body, string node = "wait")
        => client.PostAsJsonAsync($"/api/v1/waits/{run}/{node}/answer", body);

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, Guid run, string body)
        => client.PostAsync($"/api/v1/waits/{run}/wait/answer", new StringContent(body, Encoding.UTF8, "application/json"));

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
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

    private async Task SaveTypeAsync(string id, object rules, bool confirm = false)
    {
        var response = await this.admin.PutAsJsonAsync($"/api/v1/wait-types/{id}{(confirm ? "?confirm=true" : string.Empty)}", rules);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private async Task<JsonElement> TypeAsync(string id)
        => (await this.admin.GetFromJsonAsync<JsonElement>("/api/v1/wait-types")).EnumerateArray().Single(t => t.GetProperty("id").GetString() == id);

    private string AddressOf(Guid run)
        => new Uri(this.server.Services.GetRequiredService<ISignalAddresses>().CreateAsync(run, "wait", null).GetAwaiter().GetResult()).AbsolutePath;

    private async Task<Guid> StartAsync(HttpClient client, string? type, bool address = true, int beforeMs = 0, int besideMs = 0)
    {
        var created = await client.PostAsJsonAsync("/api/v1/workflows", Workflow(type, address, beforeMs, besideMs));
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var workflow = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var started = await client.PostAsJsonAsync($"/api/v1/workflows/{workflow}/execute", new { });
        return (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("executionId").GetGuid();
    }

    private Task WaitingAsync(HttpClient client, Guid run) => EventuallyAsync(async () => (await ListAsync(client)).Any(w => w.GetProperty("executionId").GetGuid() == run));

    private Task CompletedAsync(HttpClient client, Guid run) => EventuallyAsync(
        async () => (await client.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{run}/detail")).GetProperty("state").GetString() == "Completed");

    private async Task<JsonElement> OutputsAsync(HttpClient client, Guid run)
        => (await client.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{run}/nodes")).EnumerateArray()
            .Single(n => n.GetProperty("nodeId").GetString() == "wait").GetProperty("outputs");

    // A server where people sign in. The approval tests use it too.
    internal sealed class Factory(Dictionary<string, string?> settings) : WebApplicationFactory<Program>
    {
        public HttpClient As(string caller)
        {
            var client = this.CreateClient();
            client.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeader, "key of " + caller);
            return client;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            var all = new Dictionary<string, string?>
            {
                ["Persistence:Provider"] = "sqlite",
                ["Persistence:ConnectionString"] = TestSqlite.InMemory(),
                ["Signals:PublicUrl"] = "https://flow.example.com",
                ["Api:Auth:Require"] = "true",
            };
            foreach (var ((caller, roles), i) in Keys.Select((k, i) => (k, i)))
            {
                all[$"Api:Auth:ApiKeys:{i}:KeyHash"] = ApiKeyHasher.Hash("key of " + caller);
                all[$"Api:Auth:ApiKeys:{i}:CallerId"] = caller;
                for (var r = 0; r < roles.Length; r++)
                {
                    all[$"Api:Auth:ApiKeys:{i}:Roles:{r}"] = roles[r];
                }
            }

            // Not ConfigureAppConfiguration: the server reads its connection string before that is applied.
            foreach (var (key, value) in all.Concat(settings))
            {
                builder.UseSetting(key, value);
            }
        }
    }
}
