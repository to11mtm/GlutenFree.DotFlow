// <copyright file="ApprovalApiTests.cs" company="GlutenFree">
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
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

/// <summary>Plan 15a, T2, end to end: the approval step asks, waits, and goes on as approved, rejected or timed out.</summary>
public sealed class ApprovalApiTests : IAsyncLifetime
{
    private readonly ConcurrentQueue<(string Path, string? Auth, JsonElement Body)> asked = new();
    private WebApplication other = null!;
    private WaitApiTests.Factory server = null!;
    private HttpClient admin = null!;
    private HttpClient ann = null!;
    private int says = StatusCodes.Status202Accepted;

    // Runs while the other system handles the question, before the step hears that it was taken.
    private Func<JsonElement, Task> whileAsked = _ => Task.CompletedTask;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        this.other = builder.Build();
        this.other.Run(async context =>
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = JsonElement.Parse(await reader.ReadToEndAsync());
            this.asked.Enqueue((context.Request.Path, context.Request.Headers.Authorization, body));
            await this.whileAsked(body);
            context.Response.StatusCode = this.says;
            await context.Response.WriteAsync("I got " + (body.TryGetProperty("answerTo", out var address) ? address.GetString() : "nothing"));
        });
        await this.other.StartAsync();
        this.server = new WaitApiTests.Factory(new()
        {
            ["Http:Outbound:Default:Mode"] = "Unrestricted",
            ["Waits:Types:refund:Roles:0"] = "RefundApprover",
            ["Waits:Types:import:DisplayName"] = "Imports",
            ["Waits:Types:order:Replaces"] = "true",
        });
        this.admin = this.server.As("root");
        this.ann = this.server.As("ann");
    }

    public async Task DisposeAsync()
    {
        await this.server.DisposeAsync();
        await this.other.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhoeverMay_SeesTheQuestion_AndDecides(bool approved)
    {
        var run = await this.StartAsync(new { type = "refund", question = "Refund {{first.output}} €?", values = new { amount = "{{first.output}}", order = "1234" }, deadline = "3d" });
        var wait = await this.OpenAsync(this.ann, run);
        (wait.GetProperty("question").GetString(), wait.GetProperty("isApproval").GetBoolean(), wait.GetProperty("mayAnswer").GetBoolean()).Should().Be(("Refund 120 €?", true, true));
        wait.GetProperty("values").ToString().Should().Be("""{"amount":120,"order":"1234"}""");
        this.asked.Should().BeEmpty("nobody is told");

        (await AnswerAsync(this.ann, run, new { approved, comment = "because" })).StatusCode.Should().Be(HttpStatusCode.Accepted);

        await this.StateAsync(run, "Completed");
        var nodes = await this.NodesAsync(run);
        var outputs = nodes["approve"].GetProperty("outputs");
        var (yes, no) = (outputs.TryGetProperty("approved", out var a) ? a : default, outputs.TryGetProperty("rejected", out var r) ? r : default);
        (approved ? yes : no).GetProperty("comment").GetString().Should().Be("because");
        (approved ? no : yes).ValueKind.Should().Be(JsonValueKind.Undefined);
        outputs.GetProperty("answeredBy").GetProperty("caller").GetString().Should().Be("ann");
        outputs.TryGetProperty("answeredAt", out _).Should().BeTrue();
        nodes.Keys.Should().Contain(approved ? "yes" : "no").And.NotContain(approved ? "no" : "yes");
    }

    [Fact]
    public async Task AnAnswerThatSaysNeither_IsRefused_AndTheApprovalStaysOpen()
    {
        var run = await this.StartAsync(new { type = "refund", question = "Refund?", deadline = "3d" });
        await this.OpenAsync(this.ann, run);

        foreach (var answer in new object?[] { null, "yes", true, new { }, new { approved = "yes" }, new { approved = true, agreed = false }, new[] { new { approved = true } } })
        {
            var refused = await AnswerAsync(this.ann, run, answer);
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, JsonSerializer.Serialize(answer));
            (await refused.Content.ReadAsStringAsync()).Should().Contain("approval");
        }

        (await AnswerAsync(this.server.As("rita"), run, "yes")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "who may not answer doesn't hear what is wrong with it");
        (await this.OpenAsync(this.ann, run)).GetProperty("question").GetString().Should().Be("Refund?");
        (await AnswerAsync(this.ann, run, new { agreed = true })).StatusCode.Should().Be(HttpStatusCode.Accepted, "that is how the task service says it");
        await this.StateAsync(run, "Completed");
        (await this.NodesAsync(run)).Keys.Should().Contain("yes");
    }

    [Fact]
    public async Task AskedByHttp_TheOtherSystemCanAnswerAtOnce_AtTheAddress()
    {
        var url = this.other.Urls.Single() + "/ask";
        this.whileAsked = async message =>
        {
            var address = new Uri(message.GetProperty("answerTo").GetString()!).AbsolutePath;
            (await this.server.CreateClient().PostAsJsonAsync(address, new { hello = 1 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await this.server.CreateClient().PostAsJsonAsync(address, new { approved = true })).StatusCode.Should().Be(HttpStatusCode.Accepted);
        };

        var run = await this.StartAsync(new { type = "import", question = "Import?", values = new { rows = 4212 }, askBy = "http", url, bearerToken = "s3cret", deadline = "3d" });

        await this.StateAsync(run, "Completed");
        var (path, auth, body) = this.asked.Single();
        (path, auth).Should().Be(("/ask", "Bearer s3cret"));
        (body.GetProperty("id").GetString(), body.GetProperty("type").GetString(), body.GetProperty("question").GetString(), body.GetProperty("values").GetProperty("rows").GetInt32())
            .Should().Be(($"{run}/approve", "import", "Import?", 4212));
        body.GetProperty("deadline").GetDateTimeOffset().Should().BeCloseTo(DateTimeOffset.UtcNow.AddDays(3), TimeSpan.FromMinutes(1));
        var nodes = await this.NodesAsync(run);
        nodes.Keys.Should().Contain("yes");
        nodes["approve"].ToString().Should().NotContain("dfsignal1_", "the address is a secret");
    }

    [Fact]
    public async Task ATypeThatTakesNoAddress_SendsNone_AndIsNotForTheTaskService()
    {
        var url = this.other.Urls.Single();
        var run = await this.StartAsync(new { type = "refund", question = "Refund?", askBy = "http", url, deadline = "3d" });
        await this.OpenAsync(this.ann, run);
        var body = this.asked.Single().Body;
        body.TryGetProperty("answerTo", out _).Should().BeFalse();
        (body.GetProperty("executionId").GetGuid(), body.GetProperty("nodeId").GetString()).Should().Be((run, "approve"), "with these it can answer through the API");

        var refused = await this.admin.PostAsJsonAsync("/api/v1/workflows", Workflow(new { type = "refund", question = "Refund?", askBy = "task", url, deadline = "3d" }));
        refused.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("Allow the way 'address' for the type");
    }

    [Fact]
    public async Task TheTaskService_IsAskedAsItWantsToBe()
    {
        var run = await this.StartAsync(new
        {
            type = "import", taskType = "import-approval", question = "Import?", values = new { rows = 4212 }, askBy = "task", url = this.other.Urls.Single() + "/", bearerToken = "prk_1", askedBy = "local:sam", deadline = "3d",
        });
        await this.OpenAsync(this.server.As("rita"), run);

        var (path, auth, body) = this.asked.Single();

        (path, auth).Should().Be(("/api/v1/tasks", "Bearer prk_1"));
        body.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("type", "key", "correlationId", "answerTo", "values", "askedBy");
        (body.GetProperty("type").GetString(), body.GetProperty("key").GetString()).Should().Be(("import-approval", $"{run}/approve"));
        var address = new Uri(body.GetProperty("answerTo").GetString()!).AbsolutePath;
        (await this.server.CreateClient().PostAsJsonAsync(address, new { taskId = Guid.NewGuid(), outcome = "withdrawn", agreed = false })).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await this.StateAsync(run, "Completed");
        (await this.NodesAsync(run)).Keys.Should().Contain("no");
    }

    [Fact]
    public async Task ASecondRunWithTheSameReference_FailsBeforeAnybodyIsAsked_AndSaysWhatIsDifferent()
    {
        object Approval(int amount) => new { type = "import", question = "Import?", values = new { amount, order = "A-1" }, reference = "order {{first.output}}", askBy = "http", url = this.other.Urls.Single(), deadline = "3d" };
        var first = await this.StartAsync(Approval(120));
        (await this.OpenAsync(this.server.As("rita"), first)).GetProperty("reference").GetString().Should().Be("order 120");
        this.asked.Single().Body.GetProperty("reference").GetString().Should().Be("order 120");

        var second = await this.StartAsync(Approval(150));

        await this.StateAsync(second, "Failed");
        var error = (await this.admin.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{second}/detail")).GetProperty("error").GetString();
        error.Should().Contain(first.ToString()).And.Contain("'order 120'").And.Contain("Different there: amount.").And.NotContain("150");
        this.asked.Should().ContainSingle("nobody was asked a second time");
        (await this.OpenAsync(this.server.As("rita"), first)).GetProperty("mayAnswer").GetBoolean().Should().BeTrue();
        (await this.admin.GetFromJsonAsync<JsonElement>("/api/v1/waits?reference=order%20120")).GetProperty("totalCount").GetInt32().Should().Be(1);
        (await this.admin.GetFromJsonAsync<JsonElement>("/api/v1/waits?reference=order%20121")).GetProperty("totalCount").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task IfTheTypeSaysSo_TheNewerApprovalReplacesTheOlder_WhoseRunGoesOnItsOwnWay()
    {
        var approval = new { type = "order", question = "Ship?", reference = "order 1", deadline = "3d" };
        var older = await this.StartAsync(approval);
        await this.OpenAsync(this.admin, older);
        await this.StateAsync(older, "Waiting");

        var newer = await this.StartAsync(approval);

        await this.StateAsync(older, "Completed");
        var ended = (await this.NodesAsync(older))["approve"].GetProperty("outputs");
        ended.GetProperty("replaced").GetProperty("executionId").GetGuid().Should().Be(newer);
        (await this.NodesAsync(older)).Keys.Should().NotContain(new[] { "yes", "no", "late" });
        (await this.DecisionAsync(older)).Should().Be("replaced");
        await this.OpenAsync(this.admin, newer);
        (await AnswerAsync(this.admin, older, new { approved = true })).StatusCode.Should().Be(HttpStatusCode.Gone);
        (await this.ByReferenceAsync(this.admin, "order", "order 1", new { approved = true })).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await this.StateAsync(newer, "Completed");
        (await this.NodesAsync(newer)).Keys.Should().Contain("yes");
    }

    [Fact]
    public async Task AnApprovalCanBeAnsweredByItsReference_WhetherOwnOrDotFlows()
    {
        var own = await this.StartAsync(new { type = "refund", question = "Refund?", reference = "order 7", deadline = "3d" });
        var given = await this.StartAsync(new { type = "refund", question = "Refund?", deadline = "3d" });
        await this.OpenAsync(this.ann, own);
        await this.OpenAsync(this.ann, given);

        (await this.ByReferenceAsync(this.server.As("rita"), "refund", "order 7", new { approved = true })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        foreach (var (type, reference) in new[] { ("import", "order 7"), ("refund", "order 8"), ("import", $"{given}/approve"), ("refund", $"{given}/first"), ("refund", $"{Guid.NewGuid()}/approve"), ("refund", "/") })
        {
            (await this.ByReferenceAsync(this.ann, type, reference, new { approved = true })).StatusCode.Should().Be(HttpStatusCode.NotFound, $"{type} {reference}");
        }

        foreach (var body in new object[] { new { answer = new { approved = true } }, new { type = "refund", answer = new { approved = true } }, new { type = "refund", reference = "order 7" }, new { type = "refund", reference = 7, answer = 1 } })
        {
            (await this.ann.PostAsJsonAsync("/api/v1/waits/answer", body)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        (await this.ByReferenceAsync(this.ann, "refund", "order 7", new { approved = false })).StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await this.ByReferenceAsync(this.ann, "refund", $"{given}/approve", new { approved = true })).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await this.StateAsync(own, "Completed");
        await this.StateAsync(given, "Completed");
        ((await this.DecisionAsync(own)), (await this.DecisionAsync(given))).Should().Be(("rejected", "approved"));
        var workflow = (await this.admin.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{own}/detail")).GetProperty("workflowId").GetGuid();
        (await this.admin.GetFromJsonAsync<JsonElement>($"/api/v1/executions?workflowId={workflow}")).GetProperty("items")[0].GetProperty("decision").GetString().Should().Be("rejected");
    }

    [Fact]
    public async Task WithoutAnAnswer_ItAsksOnceMore_WithTheSameId()
    {
        var run = await this.StartAsync(new { type = "import", question = "Import?", askBy = "http", url = this.other.Urls.Single() + "/ask", bearerToken = "s3cret", headers = new { x = "1" }, remindAfter = "1s", deadline = "3d" });
        await EventuallyAsync(() => Task.FromResult(this.asked.Count == 2));

        var both = this.asked.ToList();
        both.Select(a => (a.Path, a.Auth)).Distinct().Should().Equal(("/ask", "Bearer s3cret"));
        both.Select(a => a.Body.GetProperty("id").GetString()).Distinct().Should().Equal($"{run}/approve");
        (both[0].Body.TryGetProperty("reminder", out _), both[1].Body.GetProperty("reminder").GetBoolean()).Should().Be((false, true));
        both[1].Body.GetProperty("answerTo").GetString().Should().Be(both[0].Body.GetProperty("answerTo").GetString());
        await Task.Delay(TimeSpan.FromSeconds(6));
        this.asked.Should().HaveCount(2, "once is enough");
        (await this.OpenAsync(this.server.As("rita"), run)).GetProperty("mayAnswer").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task AReferenceThatComesOutEmpty_IsNoReference_AndTheRunFails()
    {
        var run = await this.StartAsync(new { type = "import", question = "Import?", reference = " {{Variable.nothing}} ", deadline = "3d" });
        await this.StateAsync(run, "Failed");
    }

    [Fact]
    public async Task IfNobodyCouldBeAsked_TheRunFails_AndSaysWhy()
    {
        this.says = StatusCodes.Status422UnprocessableEntity;
        var run = await this.StartAsync(new { type = "import", question = "Import?", askBy = "http", url = this.other.Urls.Single(), deadline = "3d" });
        await this.StateAsync(run, "Failed");
        var detail = await this.admin.GetStringAsync($"/api/v1/executions/{run}/detail") + await this.admin.GetStringAsync($"/api/v1/executions/{run}/nodes");
        detail.Should().Contain("be asked for: the answer was 422. I got https://flow.example.com/").And.NotContain("dfsignal1_", "the address is a secret, also when somebody repeats it");
        (await ListAsync(this.admin)).Should().BeEmpty();
    }

    [Fact]
    public async Task WithoutAnAnswer_ItTimesOut_WhichIsNoYes()
    {
        var run = await this.StartAsync(new { type = "refund", question = "Refund?", deadline = "1s" });
        await this.StateAsync(run, "Completed");
        (await this.NodesAsync(run)).Keys.Should().Contain("late").And.NotContain(new[] { "yes", "no" });
        (await AnswerAsync(this.ann, run, new { approved = true })).StatusCode.Should().Be(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task ARejectionThatLeadsNowhere_EndsTheRunAsCompleted()
    {
        var run = await this.StartAsync(new { type = "refund", question = "Refund?", deadline = "3d" }, connectNo: false);
        await this.OpenAsync(this.ann, run);
        await AnswerAsync(this.ann, run, new { approved = false });
        await this.StateAsync(run, "Completed");
        (await this.NodesAsync(run)).Keys.Should().NotContain("yes");
    }

    [Theory]
    [InlineData("""{ "question": "x", "deadline": "1d" }""", "Choose the type")]
    [InlineData("""{ "type": "refund", "deadline": "1d" }""", "Write what people are asked")]
    [InlineData("""{ "type": "refund", "question": "x" }""", "Set a deadline")]
    [InlineData("""{ "type": "refund", "question": "x", "deadline": "1d", "askBy": "http" }""", "Set the address to ask")]
    [InlineData("""{ "type": "refund", "question": "x", "deadline": "1d", "askBy": "pigeon" }""", "pigeon")]
    [InlineData("""{ "type": "refund", "question": "x", "deadline": "1d", "remindAfter": "1h" }""", "Nobody is asked")]
    [InlineData("""{ "type": "import", "question": "x", "deadline": "1d", "askBy": "task", "url": "http://x", "remindAfter": "1h" }""", "reminds people itself")]
    [InlineData("""{ "type": "refund", "question": "x", "deadline": "1d", "askBy": "http", "url": "http://x", "remindAfter": "2d" }""", "before the deadline")]
    [InlineData("""{ "type": "refund", "question": "x", "deadline": "1d", "askBy": "http", "url": "http://x", "remindAfter": "soon" }""", "not a time to ask again")]
    [InlineData("""{ "type": "refund", "question": "x", "deadline": "1d", "reference": " " }""", "reference is empty")]
    public async Task WhatCannotWork_IsSaidWhenItIsSaved(string properties, string says)
    {
        var response = await this.admin.PostAsJsonAsync("/api/v1/workflows", Workflow(JsonElement.Parse(properties)));
        (await response.Content.ReadAsStringAsync()).Should().Contain(says);
    }

    // first → approve: approved → yes, rejected → no, timedOut → late
    private static object Workflow(object approval, bool connectNo = true)
    {
        object Node(string id, string module, object properties) => new { id, moduleId = module, name = id, properties };
        object Edge(string source, string port, string target) => new { sourceNodeId = source, sourcePortName = port, targetNodeId = target, targetPortName = "input" };
        var edges = new List<object> { Edge("first", "result", "approve"), Edge("approve", "approved", "yes"), Edge("approve", "timedOut", "late") };
        if (connectNo)
        {
            edges.Add(Edge("approve", "rejected", "no"));
        }

        var settings = JsonSerializer.Serialize(approval).Replace("first.output", "first.result", StringComparison.Ordinal);
        var nodes = new List<object>
        {
            Node("first", "builtin.script", new { language = "javascript", code = "return 120;" }),
            Node("approve", "builtin.approval", JsonElement.Parse(settings)),
            Node("yes", "builtin.passthrough", new { }),
            Node("late", "builtin.passthrough", new { }),
        };
        if (connectNo)
        {
            nodes.Add(Node("no", "builtin.passthrough", new { }));
        }

        return new { name = "approval-" + Guid.NewGuid().ToString("N"), version = "1.0.0", nodes, connections = edges };
    }

    private static async Task<List<JsonElement>> ListAsync(HttpClient client)
        => (await client.GetFromJsonAsync<JsonElement>("/api/v1/waits")).GetProperty("items").EnumerateArray().ToList();

    private static Task<HttpResponseMessage> AnswerAsync(HttpClient client, Guid run, object? answer)
        => client.PostAsJsonAsync($"/api/v1/waits/{run}/approve/answer", new { answer });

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

    private async Task<Guid> StartAsync(object approval, bool connectNo = true)
    {
        var created = await this.admin.PostAsJsonAsync("/api/v1/workflows", Workflow(approval, connectNo));
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var workflow = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var started = await this.admin.PostAsJsonAsync($"/api/v1/workflows/{workflow}/execute", new { });
        return (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("executionId").GetGuid();
    }

    private async Task<JsonElement> OpenAsync(HttpClient client, Guid run)
    {
        JsonElement? found = null;
        await EventuallyAsync(async () =>
        {
            await this.NotFailedAsync(run);
            found = (await ListAsync(client)).Where(w => w.GetProperty("executionId").GetGuid() == run).Select(w => (JsonElement?)w).SingleOrDefault();
            return found is not null;
        });
        return found!.Value;
    }

    private async Task<JsonElement> NotFailedAsync(Guid run)
    {
        var detail = await this.admin.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{run}/detail");
        return detail.GetProperty("state").GetString() == "Failed" ? throw new InvalidOperationException(detail.ToString()) : detail;
    }

    private Task StateAsync(Guid run, string state) => EventuallyAsync(async () =>
        (state == "Failed" ? await this.admin.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{run}/detail") : await this.NotFailedAsync(run)).GetProperty("state").GetString() == state);

    private Task<HttpResponseMessage> ByReferenceAsync(HttpClient client, string type, string reference, object answer)
        => client.PostAsJsonAsync("/api/v1/waits/answer", new { type, reference, answer });

    private async Task<string?> DecisionAsync(Guid run)
        => (await this.admin.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{run}/detail")).GetProperty("decision").GetString();

    private async Task<Dictionary<string, JsonElement>> NodesAsync(Guid run)
        => (await this.admin.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{run}/nodes")).EnumerateArray()
            .Where(n => n.GetProperty("state").GetString() == "Completed").ToDictionary(n => n.GetProperty("nodeId").GetString()!);
}
