// <copyright file="MessageReceiverTests.cs" company="GlutenFree">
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
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Api.Auth;
using Workflow.Api.Messages;
using Workflow.Messaging;
using Workflow.Tests.Persistence;
using Xunit;

/// <summary>
/// Plan 15a, T4, without a broker: connections, receivers and asking, with a broker that only exists here. Real NATS is in
/// <c>Workflow.Tests.Integration</c>.
/// </summary>
public sealed class MessageReceiverTests : IAsyncLifetime
{
    private const string Password = "not-for-anybody-else";

    private readonly TestDatabaseFile database = new("receivers");
    private readonly Broker broker = new();
    private readonly Dictionary<string, string?> settings = new();
    private WebApplicationFactory<Program> server = null!;
    private HttpClient admin = null!;

    public Task InitializeAsync()
    {
        this.server = this.Start();
        this.admin = As(this.server, "root");
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await this.server.DisposeAsync();
        this.database.Dispose();
    }

    [Fact]
    public async Task AConnection_IsForAdministrators_AndNeverGivesItsSecretAway()
    {
        foreach (var caller in new[] { "vic", "rita" })
        {
            (await As(this.server, caller).PutAsJsonAsync("/api/v1/message-connections/events", Connection())).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await As(this.server, caller).PostAsync("/api/v1/message-connections/events/test", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        var saved = await this.admin.PutAsJsonAsync("/api/v1/message-connections/events", Connection());
        var text = await saved.Content.ReadAsStringAsync();
        saved.StatusCode.Should().Be(HttpStatusCode.OK, text);
        JsonElement.Parse(text).GetProperty("address").GetString().Should().Be("post://one");

        var (all, names) = (await this.admin.GetStringAsync("/api/v1/message-connections"), await As(this.server, "vic").GetStringAsync("/api/v1/message-connections"));
        var audit = await this.admin.GetStringAsync("/api/v1/audit?targetType=message-connection");
        foreach (var said in new[] { text, all, names, audit })
        {
            said.Should().Contain("events").And.NotContain(Password);
        }

        all.Should().Contain("post://one");
        names.Should().NotContain("post://one", "authors see names only");
        audit.Should().Contain("message-connection.save").And.Contain("post://one");
        foreach (var file in new[] { this.database.FullPath, this.database.FullPath + "-wal" }.Where(File.Exists))
        {
            await using var open = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            await open.CopyToAsync(copy);
            copy.ToArray().AsSpan().IndexOf("not-for-anybody-else"u8).Should().Be(-1);
        }
    }

    [Fact]
    public async Task ASecretStays_UnlessItWouldGoSomewhereElse()
    {
        await this.SaveAsync("message-connections/events", Connection());
        await this.SaveAsync("message-connections/events", new { kind = "post", address = "post://one", note = "changed" });
        (await this.TestAsync("events")).Should().Be((true, "It says hello to " + Password));

        var moved = await this.admin.PutAsJsonAsync("/api/v1/message-connections/events", new { kind = "post", address = "post://elsewhere" });

        moved.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await moved.Content.ReadAsStringAsync()).Should().Contain("another address").And.Contain("Password");
        await this.SaveAsync("message-connections/events", new { kind = "post", address = "post://elsewhere", password = "new" });
        (await this.TestAsync("events")).Detail.Should().EndWith("new");
    }

    [Theory]
    [InlineData("""{ "kind": "pigeon" }""", "not a kind of connection")]
    [InlineData("""{ "kind": "post", "password": "x" }""", "missing: Address")]
    [InlineData("""{ "kind": "nats", "url": "http://x" }""", "nats://host:4222")]
    [InlineData("""{ "kind": "nats", "url": "nats://me:secret@x:4222" }""", "fields of their own")]
    [InlineData("""{ "kind": "nats", "url": "nats://x:4222", "signIn": "user", "user": "me" }""", "missing: Password")]
    [InlineData("""{ "kind": "nats", "url": "nats://x:4222", "signIn": "charm" }""", "isn't possible")]
    [InlineData("""{ "kind": "nats", "url": "nats://x:4222", "signIn": "credentials", "credentials": "x" }""", "credentials file")]
    public async Task AConnectionThatCannotWork_IsRefused(string connection, string why)
    {
        var refused = await this.admin.PutAsJsonAsync("/api/v1/message-connections/wrong", JsonElement.Parse(connection));
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).Should().Contain(why).And.NotContain("secret@");
    }

    [Fact]
    public async Task ASource_NeedsItsConnection_AndAPlaceOfItsOwn()
    {
        async Task<string> RefusedAsync(string name, object source)
        {
            var refused = await this.admin.PutAsJsonAsync("/api/v1/message-sources/" + name, source);
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            return await refused.Content.ReadAsStringAsync();
        }

        (await RefusedAsync("orders", Source())).Should().Contain("no connection 'events'");
        await this.SaveAsync("message-connections/other", new { kind = "nats", url = "nats://127.0.0.1:1" });
        (await RefusedAsync("orders", Source(connection: "other"))).Should().Contain("of the kind post");
        await this.SaveAsync("message-connections/events", Connection());
        (await RefusedAsync("orders", new { kind = "post", connection = "events" })).Should().Contain("missing: Box");
        await this.SaveAsync("message-sources/orders", Source());

        (await RefusedAsync("orders-2", Source())).Should().Contain("The source 'orders' takes its messages from the same place");
        await this.SaveAsync("message-sources/orders-2", Source(box: "b"));
        await this.SaveAsync("message-sources/orders", Source());
    }

    [Fact]
    public async Task MessagesAreConfirmedByTheVerdict_AndOnesThatFailComeAgain()
    {
        await this.ConnectAsync();
        var workflow = await this.CreateAsync(Started("orders", "body.a > 0"));

        (await this.broker.SendAsync("a", new { a = 1 }, "1")).Should().Be(MessageVerdict.Done);
        (await this.broker.SendAsync("a", new { a = 1 }, "1")).Should().Be(MessageVerdict.Done, "it came before");
        (await this.broker.SendAsync("a", new { a = 0 }, "2")).Should().Be(MessageVerdict.Done, "it is for nobody");
        await this.CreateAsync(Started("orders", "body.b.c > 0"));
        (await this.broker.SendAsync("a", new { a = 0 }, "3")).Should().Be(MessageVerdict.SetAside, "a rule has a mistake");

        await this.RunsAsync(workflow, 1);
        var kept = await this.MessagesAsync();
        kept.Select(m => (m.GetProperty("messageId").GetString(), m.GetProperty("outcome").GetString())).Should().Equal(("3", "setAside"), ("2", "ignored"), ("1", "repeated"));
        this.broker.Connected.Should().Equal(("post://one", Password));
    }

    [Fact]
    public async Task TheSourcesOwnPlaceForTheId_Counts_AndTheBrokersWhereThereIsNone()
    {
        await this.SaveAsync("message-connections/events", Connection());
        await this.SaveAsync("message-sources/orders", new { kind = "post", connection = "events", box = "a", idFrom = "body.id" });
        await this.ListeningAsync("orders");
        var workflow = await this.CreateAsync(Started("orders"));
        foreach (var (body, id) in new (object, string)[] { (new { id = 7 }, "x"), (new { id = 7 }, "y"), (new { }, "z"), (new { }, "z") })
        {
            await this.broker.SendAsync("a", body, id);
        }

        await this.RunsAsync(workflow, 2);
        (await this.MessagesAsync()).Select(m => m.GetProperty("messageId").GetString()).Should().Equal("z", "7");
    }

    [Fact]
    public async Task WhatIsTooLarge_IsSetAsideWhole()
    {
        await this.ConnectAsync();
        var workflow = await this.CreateAsync(Started("orders"));
        var large = new string('x', IncomingMessage.MaxBytes + 1);

        (await this.broker.SendAsync("a", large, "big", size: large.Length)).Should().Be(MessageVerdict.SetAside);

        await this.RunsAsync(workflow, 0);
        var kept = (await this.MessagesAsync()).Single();
        kept.GetProperty("detail").GetString().Should().Contain($"{large.Length} bytes");
        kept.GetProperty("body").ValueKind.Should().Be(JsonValueKind.Null, "a list would be too large");
        var whole = await this.admin.GetFromJsonAsync<JsonElement>($"/api/v1/message-sources/orders/messages/{kept.GetProperty("id").GetGuid()}");
        whole.GetProperty("body").GetString().Should().Be(large);
        (await As(this.server, "vic").GetAsync($"/api/v1/message-sources/orders/messages/{kept.GetProperty("id").GetGuid()}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task OneThatFailsAgainAndAgain_IsSetAside_InsteadOfComingForEver()
    {
        this.broker.Fails = true;
        await this.ConnectAsync();
        var workflow = await this.CreateAsync(Started("orders"));

        (await this.broker.SendAsync("a", new { }, "1", attempt: 1)).Should().Be(MessageVerdict.Later);
        (await this.broker.SendAsync("a", new { }, "1", attempt: MessageRouter.TriedEnough - 1)).Should().Be(MessageVerdict.Later);
        (await this.MessagesAsync()).Should().BeEmpty();
        (await this.broker.SendAsync("a", new { }, "1", attempt: MessageRouter.TriedEnough)).Should().Be(MessageVerdict.SetAside);

        var kept = (await this.MessagesAsync()).Single();
        kept.GetProperty("detail").GetString().Should().Contain("failed 10 times");
        this.broker.Fails = false;
        (await this.admin.PostAsync($"/api/v1/message-sources/orders/messages/{kept.GetProperty("id").GetGuid()}/retry", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        await this.RunsAsync(workflow, 1);
    }

    [Fact]
    public async Task AReceiverThatFails_IsStartedAgain_AndSaysWhy()
    {
        this.broker.Down = "The post is on strike.";
        await this.SaveAsync("message-connections/events", Connection());
        await this.SaveAsync("message-sources/orders", Source());
        (await this.StateAsync("orders", "waiting")).GetProperty("problem").GetString().Should().Be("The post is on strike.");
        (await this.admin.GetStringAsync("/api/v1/status")).Should().Contain("on strike");
        (await this.server.CreateClient().GetStringAsync("/api/v1/status")).Should().NotContain("on strike").And.NotContain("messageSources");

        this.broker.Down = null;
        await this.ListeningAsync("orders");
        this.broker.Cut("The line is dead.");
        (await this.StateAsync("orders", "waiting", "connecting")).GetProperty("problem").GetString().Should().Be("The line is dead.");
        await this.ListeningAsync("orders");
    }

    [Fact]
    public async Task AnUnexpectedError_IsNotShown()
    {
        this.broker.Crash = true;
        await this.SaveAsync("message-connections/events", Connection());
        await this.SaveAsync("message-sources/orders", Source());
        (await this.StateAsync("orders", "waiting")).GetProperty("problem").GetString().Should().Contain("log").And.NotContain(Password);
    }

    [Fact]
    public async Task ChangesReachAnotherServer_AndWarnWhoeverUsesThem()
    {
        await this.ConnectAsync();
        await using var second = this.Start();
        var there = As(second, "root");
        await this.ListeningAsync("orders", there);
        await this.CreateAsync(Started("orders"));
        this.broker.Connected.Should().HaveCount(2, "both listen");

        // Another password: everybody connects again.
        var asked = await this.admin.PutAsJsonAsync("/api/v1/message-connections/events", new { kind = "post", address = "post://one", password = "new" });
        asked.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await asked.Content.ReadAsStringAsync()).Should().Contain("the source 'orders'");
        await this.SaveAsync("message-connections/events?confirm=true", new { kind = "post", address = "post://one", password = "new" });
        await EventuallyAsync(() => Task.FromResult(this.broker.Connected.Count(c => c.Password == "new") == 2));

        // Another box: other messages.
        (await this.admin.PutAsJsonAsync("/api/v1/message-sources/orders", Source(box: "b"))).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await this.admin.PutAsJsonAsync("/api/v1/message-sources/orders", Source())).StatusCode.Should().Be(HttpStatusCode.OK, "nothing has changed");

        // Off: what still comes is given back, also where nobody knows yet.
        await this.SaveAsync("message-sources/orders?confirm=true", Source(enabled: false));
        await EventuallyAsync(async () => (await SourceAsync("orders", there)).GetProperty("receiver").ValueKind == JsonValueKind.Null);
        this.broker.Listening.Should().Be(0);

        (await this.admin.DeleteAsync("/api/v1/message-connections/events")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await this.admin.DeleteAsync("/api/v1/message-connections/events?confirm=true")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await this.SaveRefusedAsync(Source());
    }

    [Fact]
    public async Task ASourceThatIsTurnedOff_GivesBackWhatStillComes()
    {
        await this.ConnectAsync();
        await this.CreateAsync(Started("orders"));
        this.broker.IgnoresStop = true;
        await this.SaveAsync("message-sources/orders?confirm=true", Source(enabled: false));
        (await this.broker.SendAsync("a", new { }, "1")).Should().Be(MessageVerdict.Later);
        this.broker.IgnoresStop = false;
        this.broker.Cut("x");
    }

    [Fact]
    public async Task TheServersSettings_Win_AreLocked_AndCanReadSecretsFromFiles()
    {
        await this.ConnectAsync();
        await this.server.DisposeAsync();
        var file = Path.Combine(Path.GetDirectoryName(this.database.FullPath)!, "password");
        await File.WriteAllTextAsync(file, "from-a-file\n");
        this.settings["Messages:Connections:events:Kind"] = "post";
        this.settings["Messages:Connections:events:Address"] = "post://settings";
        this.settings["Messages:Connections:events:PasswordFile"] = file;
        this.settings["Messages:Sources:orders:Kind"] = "post";
        this.settings["Messages:Sources:orders:Connection"] = "events";
        this.settings["Messages:Sources:orders:Box"] = "c";
        this.server = this.Start();
        this.admin = As(this.server, "root");

        await this.ListeningAsync("orders");
        this.broker.Connected.Last().Should().Be(("post://settings", "from-a-file"));
        (await this.admin.PutAsJsonAsync("/api/v1/message-connections/events", Connection())).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await this.admin.DeleteAsync("/api/v1/message-connections/events?confirm=true")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await this.admin.GetFromJsonAsync<JsonElement>("/api/v1/message-connections")).EnumerateArray().Single().GetProperty("locked").GetBoolean().Should().BeTrue();
    }

    [Theory]
    [InlineData("Messages:Connections:events:Kind", "pigeon", "not a kind")]
    [InlineData("Messages:Connections:events:Adress", "post://x", "no such setting")]
    [InlineData("Messages:Connections:events:PasswordFile", "/does/not/exist", "can't be read")]
    [InlineData("Messages:Sources:orders:Signatur", "github", "no such setting")]
    public async Task AWrongSetting_StopsTheServer(string name, string value, string why)
    {
        this.settings["Messages:Connections:events:Kind"] = "post";
        this.settings["Messages:Connections:events:Address"] = "post://x";
        this.settings[name] = value;
        await using var wrong = this.Start();
        var start = () => wrong.CreateClient();
        start.Should().Throw<Exception>().Where(e => e.ToString().Contains(why, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheKinds_DescribeWhatThePagesShow()
    {
        var kinds = await As(this.server, "vic").GetFromJsonAsync<JsonElement>("/api/v1/message-kinds");
        kinds.GetProperty("sources").EnumerateArray().Select(k => (k.GetProperty("kind").GetString(), k.GetProperty("received").GetBoolean())).Should().Equal(("webhook", false), ("nats", true), ("post", true));
        var nats = kinds.GetProperty("sources")[1];
        nats.GetProperty("help").GetString().Should().Contain("no signature");
        nats.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()).Should().Equal("connection", "stream", "subject", "consumer", "startWith", "idFrom");
    }

    [Fact]
    public async Task AnApproval_AsksThroughAConnection_AndAsksAgain()
    {
        await this.SaveAsync("message-connections/events", Connection());
        await this.SaveAsync("wait-types/refund", new { });
        var run = await this.ExecuteAsync(await this.CreateAsync(Asks(new { askBy = "nats", connection = "events", sendTo = "box", remindAfter = "1s" })));

        await EventuallyAsync(() => Task.FromResult(this.broker.Sent.Count == 2));
        var (first, again) = (this.broker.Sent.First(), this.broker.Sent.Last());
        (first.Connection, first.Message.To, first.Message.Id, again.Message.Id).Should().Be((Password, "box", $"{run}/ask", $"{run}/ask/reminder"));
        var (said, saidAgain) = (JsonElement.Parse(first.Message.Body.Span), JsonElement.Parse(again.Message.Body.Span));
        said.EnumerateObject().Select(p => p.Name).Should().Equal("id", "type", "reference", "executionId", "nodeId", "question", "values", "deadline", "answerTo");
        (said.GetProperty("id").GetString(), said.GetProperty("question").GetString(), said.GetProperty("values").GetProperty("amount").GetInt32()).Should().Be(($"{run}/ask", "Refund?", 120));
        (saidAgain.GetProperty("id").GetString(), saidAgain.GetProperty("reminder").GetBoolean(), saidAgain.GetProperty("answerTo").GetString()).Should().Be(($"{run}/ask", true, said.GetProperty("answerTo").GetString()));
        (await this.admin.GetStringAsync($"/api/v1/executions/{run}/nodes")).Should().NotContain("dfsignal1_").And.NotContain(Password);

        // Somebody uses it now. Who, is only said to whoever asks: it takes reading all workflows.
        (await this.admin.GetStringAsync("/api/v1/message-connections")).Should().NotContain("receivers-");
        (await this.admin.GetStringAsync("/api/v1/message-connections?use=true")).Should().Contain("receivers-");
        (await As(this.server, "vic").GetStringAsync("/api/v1/message-connections?use=true")).Should().NotContain("receivers-");
        var asked = await this.admin.DeleteAsync("/api/v1/message-connections/events");
        asked.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await asked.Content.ReadAsStringAsync()).Should().Contain("the workflow 'receivers-");
    }

    [Fact]
    public async Task IfItCannotAsk_TheRunFailsAndSaysWhy_AndSavingWarns()
    {
        await this.SaveAsync("wait-types/refund", new { });
        var created = await this.admin.PostAsJsonAsync("/api/v1/workflows", Asks(new { askBy = "nats", connection = "events", sendTo = "box" }));
        var text = await created.Content.ReadAsStringAsync();
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        text.Should().Contain("Approval 'ask' can't ask: This server has no message connection 'events'");
        var workflow = JsonElement.Parse(text).GetProperty("id").GetGuid();
        (await this.FailureAsync(await this.ExecuteAsync(workflow))).Should().Contain("no message connection 'events'");

        await this.SaveAsync("message-connections/events", Connection());
        this.broker.Down = "The post is on strike.";
        (await this.FailureAsync(await this.ExecuteAsync(workflow))).Should().Contain("couldn't be asked for: The post is on strike.");
        foreach (var (wrong, why) in new (object, string)[] { (new { askBy = "nats", sendTo = "x" }, "Choose the connection"), (new { askBy = "nats", connection = "events" }, "where the question is sent") })
        {
            (await (await this.admin.PostAsJsonAsync("/api/v1/workflows", Asks(wrong))).Content.ReadAsStringAsync()).Should().Contain(why);
        }
    }

    [Fact]
    public async Task AConnectionCanBeLimited_ToTheWorkflowsThatMayAsk()
    {
        object Limited(params Guid[] workflows) => new { kind = "post", address = "post://one", password = Password, workflows };
        await this.SaveAsync("wait-types/refund", new { });
        await this.SaveAsync("message-connections/events", Connection());
        var (mine, other) = (await this.CreateAsync(Asks(new { askBy = "nats", connection = "events", sendTo = "box", remindAfter = "3s" })), await this.CreateAsync(Asks(new { askBy = "nats", connection = "events", sendTo = "box" })));

        var asked = await this.admin.PutAsJsonAsync("/api/v1/message-connections/events", Limited(mine));
        asked.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await asked.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("usedBy").GetArrayLength().Should().Be(1, "only the other one is affected");
        await this.SaveAsync("message-connections/events?confirm=true", Limited(mine));
        await this.SaveAsync("message-connections/events", Limited(mine, other));
        await this.SaveAsync("message-connections/events?confirm=true", Limited(mine));

        await this.ExecuteAsync(mine);
        await EventuallyAsync(() => Task.FromResult(this.broker.Sent.Count == 1));
        (await this.FailureAsync(await this.ExecuteAsync(other))).Should().Contain("limited the message connection 'events' to other workflows");
        var saved = await this.admin.PostAsJsonAsync("/api/v1/workflows", Asks(new { askBy = "nats", connection = "events", sendTo = "box" }));
        (await saved.Content.ReadAsStringAsync()).Should().Contain("to other workflows", "saving warns already");
        (await As(this.server, "vic").GetStringAsync("/api/v1/message-connections")).Should().NotContain(mine.ToString());

        // It counts for asking again as well.
        await this.SaveAsync("message-connections/events?confirm=true", Limited(Guid.NewGuid()));
        await Task.Delay(TimeSpan.FromSeconds(9));
        this.broker.Sent.Should().ContainSingle();
    }

    private static object Connection() => new { kind = "post", address = "post://one", password = Password };

    private static object Source(string box = "a", bool enabled = true, string connection = "events") => new { kind = "post", connection, box, enabled };

    private static object Node(string id, string module, object properties) => new { id, moduleId = module, name = id, properties };

    private static object Workflow(params object[] nodes) => new { name = "receivers-" + Guid.NewGuid().ToString("N"), version = "1.0.0", nodes, connections = Array.Empty<object>() };

    private static object Started(string source, string? onlyIf = null) => Workflow(Node("m", "builtin.message", new { source, onlyIf }));

    private static object Asks(object how)
    {
        var settings = JsonSerializer.SerializeToNode(how)!.AsObject();
        foreach (var (name, value) in JsonSerializer.SerializeToNode(new { type = "refund", question = "Refund?", values = new { amount = 120 }, deadline = "3d" })!.AsObject())
        {
            settings[name] = value!.DeepClone();
        }

        return Workflow(Node("ask", "builtin.approval", settings));
    }

    private static HttpClient As(WebApplicationFactory<Program> server, string caller)
    {
        var client = server.CreateClient();
        client.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeader, "key of " + caller);
        return client;
    }

    private static async Task EventuallyAsync(Func<Task<bool>> what)
    {
        for (var i = 0; i < 300; i++)
        {
            if (await what())
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("It didn't happen.");
    }

    private static async Task<JsonElement> SourceAsync(string id, HttpClient server)
        => (await server.GetFromJsonAsync<JsonElement>("/api/v1/message-sources")).EnumerateArray().Single(s => s.GetProperty("id").GetString() == id);

    private WebApplicationFactory<Program> Start()
    {
        var all = new Dictionary<string, string?>(this.settings) { ["Persistence:ConnectionString"] = this.database.ConnectionString };
        var started = new WaitApiTests.Factory(all).WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.AddSingleton<IConnectionKind>(new PostConnection());
            services.AddSingleton<IMessageSourceKind>(this.broker);
            services.AddSingleton<IMessageSender>(this.broker);
            var nats = services.Single(s => s.ServiceType == typeof(IMessageSender) && s.ImplementationType is not null);
            services.Remove(nats);
            var runs = services.Last(s => s.ServiceType == typeof(Workflow.Api.Execution.IWorkflowExecutionService));
            services.AddSingleton<Workflow.Api.Execution.IWorkflowExecutionService>(sp => FailingRuns.Around(
                (Workflow.Api.Execution.IWorkflowExecutionService)ActivatorUtilities.CreateInstance(sp, runs.ImplementationType!), () => this.broker.Fails));
        }));
        try
        {
            var host = started.Services.GetRequiredService<MessageReceiverHost>();
            host.Pause = TimeSpan.FromMilliseconds(200);
            host.LookNow(); // it is in its first, long pause
        }
        catch (InvalidOperationException)
        {
            // It doesn't start; the test wants to see that.
        }

        return started;
    }

    private async Task ConnectAsync()
    {
        await this.SaveAsync("message-connections/events", Connection());
        await this.SaveAsync("message-sources/orders", Source());
        await this.ListeningAsync("orders");
    }

    private async Task SaveAsync(string path, object what)
    {
        var saved = await this.admin.PutAsJsonAsync("/api/v1/" + path, what);
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
    }

    private async Task SaveRefusedAsync(object source)
        => (await this.admin.PutAsJsonAsync("/api/v1/message-sources/orders", source)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

    private async Task<(bool Works, string Detail)> TestAsync(string connection)
    {
        var said = await (await this.admin.PostAsync($"/api/v1/message-connections/{connection}/test", null)).Content.ReadFromJsonAsync<JsonElement>();
        return (said.GetProperty("works").GetBoolean(), said.GetProperty("detail").GetString()!);
    }

    private Task<JsonElement> ListeningAsync(string source, HttpClient? server = null) => this.StateAsync(source, server, "listening");

    private Task<JsonElement> StateAsync(string source, params string[] states) => this.StateAsync(source, null, states);

    private async Task<JsonElement> StateAsync(string source, HttpClient? server, params string[] states)
    {
        JsonElement receiver = default;
        await EventuallyAsync(async () =>
        {
            receiver = (await SourceAsync(source, server ?? this.admin)).GetProperty("receiver");
            return receiver.ValueKind == JsonValueKind.Object && states.Contains(receiver.GetProperty("state").GetString());
        });
        return receiver;
    }

    private async Task<List<JsonElement>> MessagesAsync()
        => (await this.admin.GetFromJsonAsync<JsonElement>("/api/v1/message-sources/orders/messages")).GetProperty("items").EnumerateArray().ToList();

    private async Task<Guid> CreateAsync(object workflow)
    {
        var created = await this.admin.PostAsJsonAsync("/api/v1/workflows", workflow);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task<Guid> ExecuteAsync(Guid workflow)
        => (await (await this.admin.PostAsJsonAsync($"/api/v1/workflows/{workflow}/execute", new { })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("executionId").GetGuid();

    private async Task RunsAsync(Guid workflow, int expected)
        => (await this.admin.GetFromJsonAsync<JsonElement>($"/api/v1/executions?workflowId={workflow}")).GetProperty("totalCount").GetInt32().Should().Be(expected);

    private async Task<string> FailureAsync(Guid run)
    {
        await EventuallyAsync(async () => (await this.admin.GetFromJsonAsync<JsonElement>($"/api/v1/executions/{run}/detail")).GetProperty("state").GetString() == "Failed");
        return await this.admin.GetStringAsync($"/api/v1/executions/{run}/nodes");
    }

    // Starting a run fails as if something were broken, as long as the test says so.
    private class FailingRuns : System.Reflection.DispatchProxy
    {
        private Workflow.Api.Execution.IWorkflowExecutionService inner = null!;
        private Func<bool> fails = null!;

        public static Workflow.Api.Execution.IWorkflowExecutionService Around(Workflow.Api.Execution.IWorkflowExecutionService inner, Func<bool> fails)
        {
            var proxy = Create<Workflow.Api.Execution.IWorkflowExecutionService, FailingRuns>();
            ((FailingRuns)(object)proxy).inner = inner;
            ((FailingRuns)(object)proxy).fails = fails;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
            => this.fails() ? throw new InvalidOperationException("The engine stumbled.") : method!.Invoke(this.inner, args);
    }

    private sealed class PostConnection : IConnectionKind
    {
        public string Kind => "post";

        public string Label => "Post";

        public string? Help => null;

        public IReadOnlyList<KindField> Fields { get; } = new KindField[]
        {
            new("address", "Address") { Required = true, Destination = true }, new("password", "Password") { Secret = true }, new("note", "Note"),
        };

        public IReadOnlyList<string> ProblemsOf(KindSettings settings) => Array.Empty<string>();

        public Task<string> TestAsync(KindSettings settings, CancellationToken ct) => Task.FromResult("It says hello to " + settings["password"]);
    }

    // Hands each message to one of those that listen, and says what they made of it. Its sender takes the place of NATS's.
    private sealed class Broker : IReceivedSourceKind, IMessageSender
    {
        private readonly ConcurrentDictionary<Guid, (string Box, ReceiverContext Context, TaskCompletionSource Cut)> listeners = new();

        public string Kind => "post";

        public string Way => "nats";

        public string Label => "Post";

        public string? Help => null;

        public string ConnectionKind => "post";

        public IReadOnlyList<KindField> Fields { get; } = new KindField[] { new("box", "Box") { Required = true } };

        public ConcurrentQueue<(string Address, string? Password)> Connected { get; } = new();

        public ConcurrentQueue<(string? Connection, OutgoingMessage Message)> Sent { get; } = new();

        public int Listening => this.listeners.Count;

        public string? Down { get; set; }

        public bool Crash { get; set; }

        public bool Fails { get; set; }

        public bool IgnoresStop { get; set; }

        public IReadOnlyList<string> ProblemsOf(KindSettings settings) => Array.Empty<string>();

        public string? IdFrom(KindSettings settings) => null;

        public string PlaceOf(string source, KindSettings settings) => settings["box"]!;

        public async Task ReceiveAsync(ReceiverContext context, CancellationToken ct)
        {
            if (this.Crash)
            {
                throw new InvalidOperationException("It broke, with " + context.Connection!["password"]);
            }

            if (this.Down is { } why)
            {
                throw new MessagingException(why);
            }

            var (id, cut) = (Guid.NewGuid(), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            this.Connected.Enqueue((context.Connection!["address"]!, context.Connection["password"]));
            this.listeners[id] = (context.Settings["box"]!, context, cut);
            context.Listening();
            try
            {
                await (this.IgnoresStop ? cut.Task : Task.WhenAny(cut.Task, Task.Delay(Timeout.Infinite, ct)).Unwrap());
                while (this.IgnoresStop)
                {
                    await Task.Delay(10, CancellationToken.None);
                }
            }
            catch (OperationCanceledException) when (this.IgnoresStop)
            {
                await cut.Task;
            }
            finally
            {
                this.listeners.TryRemove(id, out _);
            }
        }

        public void Cut(string why)
        {
            foreach (var listener in this.listeners.Values)
            {
                listener.Cut.TrySetException(new MessagingException(why));
            }
        }

        public Task<MessageVerdict> SendAsync(string box, object body, string id, int size = 2, long attempt = 1)
            => this.listeners.Values.First(l => l.Box == box).Context.HandleAsync(
                new IncomingMessage(JsonSerializer.SerializeToElement(body), new Dictionary<string, string>(), new Dictionary<string, string>(), DateTimeOffset.UtcNow) { Id = id, Size = size, Attempt = attempt });

        public Task SendAsync(KindSettings connection, OutgoingMessage message, CancellationToken ct)
        {
            if (this.Down is { } why)
            {
                throw new MessagingException(why);
            }

            this.Sent.Enqueue((connection["password"], message));
            return Task.CompletedTask;
        }
    }
}
