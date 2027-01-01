// <copyright file="NatsMessageTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Messages;

using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Testcontainers.Nats;
using Testcontainers.PostgreSql;
using Workflow.Api.Messages;
using Workflow.Messaging;
using Workflow.Tests.Persistence;
using Xunit;

/// <summary>One NATS with JetStream for all tests of a class. Each test has a stream of its own.</summary>
public sealed class NatsFixture : IAsyncLifetime
{
    private readonly NatsContainer container = new NatsBuilder().WithImage("nats:2.10-alpine").WithCommand("-js").Build();

    /// <summary>Gets a connection for the tests themselves.</summary>
    public NatsConnection Nats { get; private set; } = null!;

    /// <summary>Gets the address.</summary>
    public string Url { get; private set; } = string.Empty;

    /// <inheritdoc/>
    public async Task InitializeAsync()
    {
        await this.container.StartAsync();
        this.Url = $"nats://{this.container.Hostname}:{this.container.GetMappedPublicPort(4222)}";
        this.Nats = new NatsConnection(new NatsOpts { Url = this.Url });
    }

    /// <inheritdoc/>
    public async Task DisposeAsync()
    {
        await this.Nats.DisposeAsync();
        await this.container.DisposeAsync();
    }
}

/// <summary>Plan 15a, T4, with a real NATS: messages start workflows once or answer runs, whatever happens in between.</summary>
[Trait("Category", "Integration")]
public sealed class NatsMessageTests : IClassFixture<NatsFixture>, IAsyncLifetime
{
    private readonly NatsFixture nats;
    private readonly NatsJSContext stream;
    private readonly string name = "T" + Guid.NewGuid().ToString("N");
    private readonly TestDatabaseFile database = new("nats");

    public NatsMessageTests(NatsFixture nats)
    {
        this.nats = nats;
        this.stream = new NatsJSContext(nats.Nats);
    }

    /// <inheritdoc/>
    public async Task InitializeAsync()
        => await this.stream.CreateStreamAsync(new StreamConfig(this.name, new[] { this.name + ".>" }) { DuplicateWindow = TimeSpan.FromMilliseconds(200) });

    /// <inheritdoc/>
    public Task DisposeAsync()
    {
        this.database.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task AMessageStartsAWorkflow_Once_AlsoOneFromBeforeTheServerWasUp()
    {
        await this.PublishAsync("orders.created", new { order = 11 }, "m-1");
        await using var server = this.Start();
        var workflow = await server.CreateAsync(NatsServer.Started("orders"));
        await server.PutAsync("message-sources/orders", this.Source());
        await NatsServer.EventuallyAsync(async () => await server.RunsAsync(workflow) == 1, "the message from before is taken");

        // NATS's own check for copies is over by now.
        await Task.Delay(400);
        await this.PublishAsync("orders.created", new { order = 11 }, "m-1");
        await this.PublishAsync("orders.created", new { order = 12 });
        await this.PublishAsync("other.created", new { order = 13 });
        await NatsServer.EventuallyAsync(async () => await server.RunsAsync(workflow) == 2, "one without an id starts a run as well");
        await this.ConfirmedAsync("dotflow-orders");

        (await server.RunsAsync(workflow)).Should().Be(2);
        var messages = await server.MessagesAsync("orders");
        messages.Should().HaveCount(2).And.Contain(("m-1", "repeated"));
        messages.Select(m => m.Id).Should().ContainMatch($"{this.name}/3/*", "it is known by its place in the stream");
        var shown = (await server.GetAsync("message-sources/orders/messages")).GetProperty("items").EnumerateArray().First(m => m.GetProperty("messageId").GetString() != "m-1");
        shown.GetProperty("headers").GetProperty("nats-subject").GetString().Should().Be($"{this.name}.orders.created");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheServerDiesBetweenStoringAndConfirming_AndItStillHappensOnce(bool answer)
    {
        var died = new TaskCompletionSource();
        Guid workflow;
        Guid? run = null;
        await using (var first = this.Start(k => new DiesBeforeConfirming((IReceivedSourceKind)k, died)))
        {
            workflow = await first.CreateAsync(answer ? this.Asks(new { askBy = "none" }) : NatsServer.Started("orders"));
            if (answer)
            {
                run = await first.ExecuteAsync(workflow);
                await NatsServer.EventuallyAsync(async () => await first.StateOfRunAsync(run.Value) == "Waiting", "the run waits");
            }

            await first.PutAsync("message-sources/orders?confirm=true", this.Source());
            await first.ListeningAsync("orders");
            await this.PublishAsync("orders.x", new { reference = run is null ? null : $"{run}/ask", approved = true });
            await died.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }

        (await this.ConsumerAsync("dotflow-orders")).NumAckPending.Should().Be(1, "nobody has confirmed it");

        await using var second = this.Start();
        await second.ListeningAsync("orders");
        await this.ConfirmedAsync("dotflow-orders");

        (await second.RunsAsync(workflow)).Should().Be(1);
        (await second.MessagesAsync("orders")).Should().ContainSingle().Which.Outcome.Should().BeOneOf("repeated", "tooLate");
        if (run is { } waited)
        {
            await NatsServer.EventuallyAsync(async () => await second.StateOfRunAsync(waited) == "Completed", "the run has gone on");
        }
    }

    [Fact]
    public async Task WhatCannotBeDealtWithNow_ComesAgain()
    {
        var tries = new ConcurrentQueue<long>();
        await using var server = this.Start(k => new NotAtFirst((IReceivedSourceKind)k, tries));
        var workflow = await server.CreateAsync(NatsServer.Started("orders"));
        await server.PutAsync("message-sources/orders", this.Source());
        await server.ListeningAsync("orders");

        await this.PublishAsync("orders.x", new { });

        await NatsServer.EventuallyAsync(() => Task.FromResult(tries.Count == 1), "it was given back");
        var back = DateTime.UtcNow;
        await NatsServer.EventuallyAsync(async () => await server.RunsAsync(workflow) == 1, "it came again");
        (DateTime.UtcNow - back).Should().BeGreaterThan(TimeSpan.FromSeconds(3.5), "not at once: whatever it was needs time");
        tries.Should().Equal(1, 2);
        await this.ConfirmedAsync("dotflow-orders");
    }

    [Fact]
    public async Task AnApprovalAsksOverNats_AndIsAnsweredOverNats_AfterARestart()
    {
        await this.stream.CreateStreamAsync(new StreamConfig(this.name + "q", new[] { this.name + "q.>" }));
        Guid run;
        await using (var first = this.Start())
        {
            await first.PutAsync("message-sources/orders", this.Source());
            run = await first.ExecuteAsync(await first.CreateAsync(this.Asks(new { askBy = "nats", connection = "events", sendTo = this.name + "q.refunds", remindAfter = "1s" })));
            await NatsServer.EventuallyAsync(async () => await first.StateOfRunAsync(run) == "Waiting", "the run waits");
            await NatsServer.EventuallyAsync(async () => (await this.stream.GetStreamAsync(this.name + "q")).Info.State.Messages == 2, "it asks again, and NATS doesn't take that for a copy");
        }

        var consumer = await this.stream.CreateOrUpdateConsumerAsync(this.name + "q", new ConsumerConfig("reader"));
        var question = (await consumer.NextAsync<string>())!;
        question.Headers!["Nats-Msg-Id"].ToString().Should().Be($"{run}/ask");
        var body = JsonElement.Parse(question.Data!);
        (body.GetProperty("id").GetString(), body.GetProperty("values").GetProperty("amount").GetInt32()).Should().Be(($"{run}/ask", 120));
        var again = JsonElement.Parse((await consumer.NextAsync<string>())!.Data!);
        (again.GetProperty("id").GetString(), again.GetProperty("reminder").GetBoolean()).Should().Be(($"{run}/ask", true));

        // While no server runs.
        await this.PublishAsync("orders.decided", new { reference = body.GetProperty("reference").GetString(), approved = false, comment = "no" });
        await using var second = this.Start();

        await NatsServer.EventuallyAsync(async () => await second.StateOfRunAsync(run) == "Completed", "the run has gone on");
        var outputs = (await second.GetAsync($"executions/{run}/nodes")).EnumerateArray().Single(n => n.GetProperty("nodeId").GetString() == "ask").GetProperty("outputs");
        outputs.GetProperty("rejected").GetProperty("comment").GetString().Should().Be("no");
        outputs.GetProperty("answeredBy").GetProperty("way").GetString().Should().Be("source:orders");
    }

    [Fact]
    public async Task ASubjectThatNoStreamTakes_IsSaid()
    {
        await using var server = this.Start();
        var run = await server.ExecuteAsync(await server.CreateAsync(this.Asks(new { askBy = "nats", connection = "events", sendTo = "nowhere." + this.name })));
        await NatsServer.EventuallyAsync(async () => await server.StateOfRunAsync(run) == "Failed", "the run fails");
        (await server.GetAsync($"executions/{run}/nodes")).ToString().Should().Contain("No JetStream stream takes the subject");
    }

    [Fact]
    public async Task WhatIsMissing_IsSaid_AndFoundOnceItIsThere()
    {
        await using var server = this.Start();
        await server.PutAsync("message-sources/orders", new { kind = "nats", connection = "events", stream = this.name + "later" });
        await NatsServer.EventuallyAsync(async () => (await server.SourceAsync("orders")).Problem?.Contains("no such stream", StringComparison.Ordinal) == true, "it says that the stream is missing");
        await this.stream.CreateStreamAsync(new StreamConfig(this.name + "later", new[] { this.name + "later" }));
        await server.ListeningAsync("orders");

        // Somebody deletes the consumer. It is made again.
        await this.stream.DeleteConsumerAsync(this.name + "later", "dotflow-orders");
        await NatsServer.EventuallyAsync(
            async () =>
            {
                try
                {
                    return (await this.stream.GetConsumerAsync(this.name + "later", "dotflow-orders")).Info.NumWaiting > 0;
                }
                catch (NatsJSApiException)
                {
                    return false;
                }
            },
            "the consumer is back",
            60);
    }

    [Fact]
    public async Task AConsumerThatCouldLoseMessages_IsNotUsed_AndAnotherSubjectIsTakenOver()
    {
        await this.stream.CreateOrUpdateConsumerAsync(this.name, new ConsumerConfig("careless") { AckPolicy = ConsumerConfigAckPolicy.None });
        await this.stream.CreateOrUpdateConsumerAsync(this.name, new ConsumerConfig("mine") { FilterSubject = this.name + ".old", MaxDeliver = 3, AckWait = TimeSpan.FromSeconds(7) });
        await this.stream.CreateOrUpdateConsumerAsync(this.name, new ConsumerConfig("givesup") { FilterSubject = this.name + ".orders.>", MaxDeliver = 3 });
        await using var server = this.Start();
        await server.PutAsync("message-sources/careless", this.Source("careless"));
        await server.PutAsync("message-sources/mine", this.Source("mine"));
        await NatsServer.EventuallyAsync(async () => (await server.SourceAsync("careless")).Problem?.Contains("could be lost", StringComparison.Ordinal) == true, "it says why");
        await server.ListeningAsync("mine");
        await server.PutAsync("message-sources/givesup", this.Source("givesup"));
        await server.ListeningAsync("givesup");
        (await this.ConsumerAsync("givesup")).Config.MaxDeliver.Should().Be(-1, "the last attempt could be one that failed");
        var config = (await this.ConsumerAsync("mine")).Config;
        (config.FilterSubject, config.MaxDeliver, config.AckWait).Should().Be(($"{this.name}.orders.>", -1, TimeSpan.FromSeconds(7)));
    }

    [Fact]
    public async Task ASourceThatBeginsWithNewMessages_LeavesTheOldOnes()
    {
        await this.PublishAsync("orders.x", new { old = true }, "old");
        await using var server = this.Start();
        await server.PutAsync("message-sources/orders", new { kind = "nats", connection = "events", stream = this.name, subject = this.name + ".orders.>", startWith = "new" });
        await server.ListeningAsync("orders");
        await this.PublishAsync("orders.x", new { old = false }, "new");
        await NatsServer.EventuallyAsync(async () => (await server.MessagesAsync("orders")).Count > 0, "the new one came");
        (await server.MessagesAsync("orders")).Should().Equal(("new", "ignored"));
    }

    [Fact]
    public async Task TwoServers_AndManyMessages_EachOnce()
    {
        const int Many = 400;
        await using var postgres = new PostgreSqlBuilder().WithImage("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var ports = new[] { NatsAwayTests.FreePort(), NatsAwayTests.FreePort() };
        Dictionary<string, string?> Settings(int port) => new()
        {
            ["Persistence:Provider"] = "postgres",
            ["Persistence:ConnectionString"] = postgres.GetConnectionString(),
            ["Cluster:Enabled"] = "true",
            ["Cluster:Hostname"] = "127.0.0.1",
            ["Cluster:Port"] = port.ToString(),
            ["Cluster:SeedNodes:0"] = $"akka.tcp://dotflow@127.0.0.1:{ports[0]}",
            ["Cluster:MinimumMembers"] = "1",
        };
        var took = new ConcurrentDictionary<string, int>();
        await using var one = this.Start(k => new Counts((IReceivedSourceKind)k, "one", took), Settings(ports[0]));
        var workflow = await one.CreateAsync(NatsServer.Started("orders"));
        await one.PutAsync("message-sources/orders", this.Source());
        await using var two = this.Start(k => new Counts((IReceivedSourceKind)k, "two", took), Settings(ports[1]));
        await Task.WhenAll(one.ListeningAsync("orders"), two.ListeningAsync("orders"));

        await Parallel.ForEachAsync(Enumerable.Range(0, Many), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, _) => await this.PublishAsync("orders.x", new { i }, i % 2 == 0 ? "m-" + i : null));
        await this.ConfirmedAsync("dotflow-orders", 90);

        (await one.RunsAsync(workflow)).Should().Be(Many);
        took.Keys.Should().BeEquivalentTo("one", "two");
        took.Values.Sum().Should().Be(Many, "no message was given to both");
    }

    private NatsServer Start(Func<IMessageSourceKind, IMessageSourceKind>? around = null, Dictionary<string, string?>? more = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Persistence:Provider"] = "sqlite",
            ["Persistence:ConnectionString"] = this.database.ConnectionString,
            ["Messages:Connections:events:Kind"] = "nats",
            ["Messages:Connections:events:Url"] = this.nats.Url,
            ["Messages:Connections:events:SignIn"] = "none",
            ["Waits:Types:refund:Answers:0:Source"] = "orders",
            ["Waits:Types:refund:Answers:0:ReferenceFrom"] = "body.reference",
            ["Waits:Types:refund:Answers:0:OnlyIf"] = "!!body.reference",
            ["Signals:PublicUrl"] = "https://flow.example.com",
        };
        foreach (var (key, value) in more ?? new())
        {
            settings[key] = value;
        }

        return new NatsServer(settings, around);
    }

    private object Source(string? consumer = null) => new { kind = "nats", connection = "events", stream = this.name, subject = this.name + ".orders.>", consumer };

    private object Asks(object how)
    {
        var settings = JsonSerializer.SerializeToNode(how)!.AsObject();
        foreach (var (key, value) in JsonSerializer.SerializeToNode(new { type = "refund", question = "Refund?", values = new { amount = 120 }, deadline = "3d" })!.AsObject())
        {
            settings[key] = value!.DeepClone();
        }

        return NatsServer.Workflow(NatsServer.Node("ask", "builtin.approval", settings));
    }

    private async Task PublishAsync(string subject, object body, string? id = null)
        => (await this.stream.PublishAsync($"{this.name}.{subject}", JsonSerializer.Serialize(body), opts: id is null ? null : new NatsJSPubOpts { MsgId = id })).EnsureSuccess();

    private async Task<ConsumerInfo> ConsumerAsync(string consumer) => (await this.stream.GetConsumerAsync(this.name, consumer)).Info;

    private Task ConfirmedAsync(string consumer, int seconds = 30) => NatsServer.EventuallyAsync(
        async () => await this.ConsumerAsync(consumer) is { NumPending: 0, NumAckPending: 0 }, "everything is confirmed", seconds);

    // Passes everything on, but the handling of messages is the test's.
    private abstract class Around(IReceivedSourceKind inner) : IReceivedSourceKind
    {
        public string Kind => inner.Kind;

        public string Label => inner.Label;

        public string? Help => inner.Help;

        public string? ConnectionKind => inner.ConnectionKind;

        public IReadOnlyList<KindField> Fields => inner.Fields;

        public IReadOnlyList<string> ProblemsOf(KindSettings settings) => inner.ProblemsOf(settings);

        public string? IdFrom(KindSettings settings) => inner.IdFrom(settings);

        public string PlaceOf(string source, KindSettings settings) => inner.PlaceOf(source, settings);

        public Task ReceiveAsync(ReceiverContext context, CancellationToken ct)
            => inner.ReceiveAsync(context with { HandleAsync = m => this.HandleAsync(context, m) }, ct).WaitAsync(ct);

        protected abstract Task<MessageVerdict> HandleAsync(ReceiverContext context, IncomingMessage message);
    }

    // What it did is stored. After that the connection breaks off without a word, as if the server had been switched off.
    private sealed class DiesBeforeConfirming(IReceivedSourceKind inner, TaskCompletionSource died) : Around(inner)
    {
        protected override async Task<MessageVerdict> HandleAsync(ReceiverContext context, IncomingMessage message)
        {
            (await context.HandleAsync(message)).Should().Be(MessageVerdict.Done);
            died.TrySetResult();
            throw new InvalidOperationException("The server is dead.");
        }
    }

    private sealed class NotAtFirst(IReceivedSourceKind inner, ConcurrentQueue<long> tries) : Around(inner)
    {
        protected override async Task<MessageVerdict> HandleAsync(ReceiverContext context, IncomingMessage message)
        {
            tries.Enqueue(message.Attempt);
            return message.Attempt == 1 ? MessageVerdict.Later : await context.HandleAsync(message);
        }
    }

    private sealed class Counts(IReceivedSourceKind inner, string server, ConcurrentDictionary<string, int> took) : Around(inner)
    {
        protected override Task<MessageVerdict> HandleAsync(ReceiverContext context, IncomingMessage message)
        {
            took.AddOrUpdate(server, 1, (_, n) => n + 1);
            return context.HandleAsync(message);
        }
    }
}
