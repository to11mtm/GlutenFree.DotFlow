// <copyright file="ClusterRealTimeEventsTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using System.Collections.Concurrent;
using System.Text;
using Akka.Actor;
using Akka.Cluster;
using FluentAssertions;
using LanguageExt;
using Workflow.Api.Contracts.RealTime;
using Workflow.Api.RealTime;
using Workflow.Core.Models;
using Workflow.Engine.Actors;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Xunit;

/// <summary>
/// Phase 4.4 — a browser connected to any node sees a run executing on another one. Three real
/// ActorSystems on loopback: A and B run a bridge with a recording hub, C stands in for a third
/// bridge and keeps the envelopes it is sent. Engine events are published straight to B's EventStream.
/// </summary>
[Collection(ClusterCollection.Name)]
public sealed class ClusterRealTimeEventsTests : IClassFixture<ClusterRealTimeEventsTests.Nodes>
{
    private readonly Nodes nodes;

    public ClusterRealTimeEventsTests(Nodes nodes) => this.nodes = nodes;

    [Fact]
    public async Task EveryEventKindRaisedOnB_ReachesClientsOfAAndBOnce_InOrder()
    {
        var (a, b) = (this.nodes.A, this.nodes.B);
        var (id, wf) = (Guid.NewGuid(), Guid.NewGuid());
        b.Knows(id, wf);
        var now = DateTimeOffset.UtcNow;
        var expected = new[]
        {
            "ExecutionStarted", "NodeStarted", "ExecutionProgress", "StreamProgress", "NodeCompleted", "NodeFailed",
            "StreamProgress", "ExecutionCancelled", "ExecutionFailed", "ExecutionCompleted",
        };

        b.Publish(new ExecutionStateChanged(id, ExecutionState.Pending, ExecutionState.Running, now));
        b.Publish(new NodeStateChanged("n1", id, NodeExecutionState.Pending, NodeExecutionState.Running, now));
        b.Publish(new ProgressUpdate(id, 40, "n1", 2, 5));
        b.Publish(new StreamRegionProgress(id, 0, new Dictionary<string, long> { ["src"] = 7 }, TimeSpan.FromMilliseconds(5), now, Completed: false));
        b.Publish(new NodeExecutionCompleted("n1", default, id, TimeSpan.FromMilliseconds(12)));
        b.Publish(new NodeExecutionFailed("n2", new InvalidOperationException("node broke"), id, TimeSpan.FromMilliseconds(3)));
        b.Publish(new StreamRegionProgress(id, 0, new Dictionary<string, long> { ["src"] = 9 }, TimeSpan.FromMilliseconds(8), now));
        b.Publish(new WorkflowFailed(id, new OperationCanceledException("stopped"), TimeSpan.FromSeconds(1), Option<HashMap<string, object?>>.None) { Cancelled = true });
        b.Publish(new WorkflowFailed(id, new InvalidOperationException("run broke"), TimeSpan.FromSeconds(1), Option<HashMap<string, object?>>.None));
        b.Publish(new WorkflowCompleted(id, default, TimeSpan.FromSeconds(2)));

        await Wait.UntilAsync(() => a.Hub.For(id).Count >= expected.Length && b.Hub.For(id).Count >= expected.Length, "both nodes' clients to get every event");
        await this.SettleAsync();

        foreach (var node in new[] { a, b })
        {
            var deliveries = node.Hub.For(id);
            deliveries.Select(d => d.Method).Should().Equal(expected, because: "each client gets each event exactly once, in order");
            deliveries.Should().OnlyContain(d => d.Groups.Contains(RealTimeGroups.Execution(id)) && d.Groups.Contains(RealTimeGroups.All) && d.Groups.Contains(RealTimeGroups.Workflow(wf)));
        }

        a.Hub.For(id).Select(d => d.Payload).OfType<ExecutionStartedEvent>().Single().WorkflowId.Should().Be(wf);
        a.Hub.For(id).Select(d => d.Payload).OfType<StreamProgressEvent>().Last().ItemCounts["src"].Should().Be(9);
        a.Hub.For(id).Select(d => d.Payload).OfType<NodeFailedEvent>().Single().Error.Should().Be("node broke");
        a.Hub.For(id).Select(d => d.Payload).OfType<ExecutionProgressEvent>().Single().Should().BeEquivalentTo(
            b.Hub.For(id).Select(d => d.Payload).OfType<ExecutionProgressEvent>().Single());
    }

    [Fact]
    public async Task ReceivingNodes_NeverRepublish_AndNeverReadTheDatabase()
    {
        var (a, b) = (this.nodes.A, this.nodes.B);
        var (id, wf) = (Guid.NewGuid(), Guid.NewGuid());
        b.Knows(id, wf);
        var publishedByA = a.Bridge.PublishedCount;
        var publishedByB = b.Bridge.PublishedCount;
        var readsOnA = a.HistoryReads;
        var readsOnB = b.HistoryReads;

        b.Publish(new ExecutionStateChanged(id, ExecutionState.Pending, ExecutionState.Running, DateTimeOffset.UtcNow));
        b.Publish(new NodeStateChanged("n1", id, NodeExecutionState.Pending, NodeExecutionState.Running, DateTimeOffset.UtcNow));
        b.Publish(new NodeExecutionCompleted("n1", default, id, TimeSpan.FromMilliseconds(1)));
        b.Publish(new WorkflowCompleted(id, default, TimeSpan.FromMilliseconds(1)));

        await Wait.UntilAsync(() => a.Hub.For(id).Count >= 4 && b.Hub.For(id).Count >= 4, "all four events on both nodes");
        b.Bridge.PublishedCount.Should().Be(publishedByB + 4);
        b.HistoryReads.Should().Be(readsOnB + 1, because: "the origin resolves it once and caches it for the run");
        await this.SettleAsync();

        a.Bridge.PublishedCount.Should().Be(publishedByA, because: "a node that receives an event only delivers it");
        this.nodes.Envelopes.Count(e => e.ExecutionId == id).Should().Be(4, because: "the third node was sent each event once; a republish would send more");
        a.HistoryReads.Should().Be(readsOnA, because: "the receiving node takes the workflow id from the envelope");
        a.Hub.For(id).Should().OnlyContain(d => d.Groups.Contains(RealTimeGroups.Workflow(wf)));
    }

    [Fact]
    public async Task ASecretInAnError_NeverReachesTheWire()
    {
        var (a, b) = (this.nodes.A, this.nodes.B);
        var id = Guid.NewGuid();
        const string secret = "hunter2-token";
        var definition = new WorkflowDefinition(
            id, "wf", null, new Version(1, 0), Arr<NodeDefinition>.Empty, Arr<ConnectionDefinition>.Empty,
            HashMap<string, VariableDefinition>.Empty.Add("token", new VariableDefinition("token", PropertyType.String, null, IsSecret: true)));
        ExecutionSecrets.Set(id, SecretRedactor.For(definition, new[] { new KeyValuePair<string, object?>("token", secret) }));

        try
        {
            // The executor redacts before it publishes; publish exactly what it does~
            var redactor = ExecutionSecrets.For(id);
            b.Publish(new NodeExecutionFailed("n1", ExecutionSecrets.Error(redactor, new InvalidOperationException($"login failed with {secret}")), id, TimeSpan.Zero));
            b.Publish(new WorkflowFailed(id, ExecutionSecrets.Error(redactor, new InvalidOperationException($"run failed with {secret}")), TimeSpan.Zero, Option<HashMap<string, object?>>.None));
            b.Publish(new WorkflowFailed(id, ExecutionSecrets.Error(redactor, new OperationCanceledException($"cancelled with {secret}")), TimeSpan.Zero, Option<HashMap<string, object?>>.None) { Cancelled = true });

            await Wait.UntilAsync(() => a.Hub.For(id).Count >= 3 && b.Hub.For(id).Count >= 3, "three failures on both nodes");
            await Wait.UntilAsync(() => this.nodes.Envelopes.Count(e => e.ExecutionId == id) >= 3, "the envelopes");
        }
        finally
        {
            ExecutionSecrets.Remove(id);
        }

        var wire = this.nodes.Envelopes.Where(e => e.ExecutionId == id).Select(e => Encoding.UTF8.GetString(e.Json)).ToList();
        wire.Should().HaveCount(3).And.OnlyContain(json => !json.Contains(secret, StringComparison.Ordinal) && json.Contains("\\u2022", StringComparison.Ordinal));
        foreach (var node in new[] { a, b })
        {
            node.Hub.For(id).Select(d => d.Payload).Should().NotContain(p => p.ToString()!.Contains(secret, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task TheEnvelope_CarriesNoOutputs()
    {
        var (a, b) = (this.nodes.A, this.nodes.B);
        var id = Guid.NewGuid();
        var outputs = HashMap<string, object?>.Empty.Add("password", "outputs-secret-value");

        b.Publish(new NodeExecutionCompleted("n1", outputs, id, TimeSpan.FromMilliseconds(1)));
        b.Publish(new WorkflowCompleted(id, outputs, TimeSpan.FromMilliseconds(1)));
        b.Publish(new WorkflowFailed(id, new InvalidOperationException("x"), TimeSpan.Zero, Option<HashMap<string, object?>>.Some(outputs)));

        await Wait.UntilAsync(() => this.nodes.Envelopes.Count(e => e.ExecutionId == id) >= 3 && a.Hub.For(id).Count >= 3, "the envelopes");

        foreach (var envelope in this.nodes.Envelopes.Where(e => e.ExecutionId == id))
        {
            var json = Encoding.UTF8.GetString(envelope.Json);
            json.Should().NotContain("outputs-secret-value").And.NotContainEquivalentOf("password").And.NotContainEquivalentOf("outputs");
        }
    }

    [Fact]
    public async Task AnUnknownKind_IsIgnored_WithALogLine()
    {
        var (a, b) = (this.nodes.A, this.nodes.B);
        var id = Guid.NewGuid();
        var toA = b.System.ActorSelection(new RootActorPath(Cluster.Get(a.System).SelfAddress) / "user" / ExecutionEventBridge.ReceiverName);

        toA.Tell(new RealTimeEventEnvelope(id, null, (RealTimeEventKind)99, Encoding.UTF8.GetBytes("{}")));

        await Wait.UntilAsync(() => a.Logger.Lines.Any(l => l.Contains("unknown kind 99", StringComparison.Ordinal) && l.Contains(id.ToString(), StringComparison.Ordinal)), "the log line");

        // A kind this node does know still gets through afterwards, so the bridge went on~
        b.Publish(new WorkflowCompleted(id, default, TimeSpan.Zero));
        await Wait.UntilAsync(() => a.Hub.For(id).Count >= 1, "a later event");
        a.Hub.For(id).Should().ContainSingle().Which.Method.Should().Be("ExecutionCompleted");
    }

    /// <summary>One more event, seen by everyone, so anything looped or duplicated has had time to show up.</summary>
    private async Task SettleAsync()
    {
        var sentinel = Guid.NewGuid();
        this.nodes.B.Publish(new WorkflowCompleted(sentinel, default, TimeSpan.Zero));
        await Wait.UntilAsync(() => this.nodes.A.Hub.For(sentinel).Count >= 1 && this.nodes.B.Hub.For(sentinel).Count >= 1, "the sentinel");
        await Wait.UntilAsync(() => this.nodes.Envelopes.Any(e => e.ExecutionId == sentinel), "the sentinel envelope");
    }

    /// <summary>The cluster, shared by the tests of this class (forming one takes a few seconds).</summary>
    public sealed class Nodes : IAsyncLifetime
    {
        private readonly List<ActorSystem> systems = new();

        public BridgeNode A { get; private set; } = null!;

        public BridgeNode B { get; private set; } = null!;

        public ConcurrentQueue<RealTimeEventEnvelope> Envelopes { get; } = new();

        public async Task InitializeAsync()
        {
            var first = ActorSystem.Create(ClusterOptions.SystemName, ClusterHocon.Build(Options(Array.Empty<string>())));
            this.systems.Add(first);
            var firstCluster = Akka.Cluster.Cluster.Get(first);
            firstCluster.Join(firstCluster.SelfAddress);
            var seed = firstCluster.SelfAddress.ToString();
            for (var i = 0; i < 2; i++)
            {
                this.systems.Add(ActorSystem.Create(ClusterOptions.SystemName, ClusterHocon.Build(Options(new[] { seed }))));
            }

            await Wait.UntilAsync(
                () => this.systems.All(s =>
                {
                    var state = Akka.Cluster.Cluster.Get(s).State;
                    return state.Members.Count == 3 && state.Members.All(m => m.Status == MemberStatus.Up);
                }),
                "three Up members");

            this.A = new BridgeNode(this.systems[0], clustered: true);
            this.B = new BridgeNode(this.systems[1], clustered: true);
            await this.A.StartAsync();
            await this.B.StartAsync();
            this.systems[2].ActorOf(Props.Create(() => new EnvelopeProbe(this.Envelopes)), ExecutionEventBridge.ReceiverName);

            // The registrations travel by gossip: publish until both other nodes have heard from B~
            var warmup = Guid.NewGuid();
            await Wait.UntilAsync(
                () =>
                {
                    this.B.Publish(new WorkflowCompleted(warmup, default, TimeSpan.Zero));
                    return this.A.Hub.For(warmup).Count > 0 && this.Envelopes.Any(e => e.ExecutionId == warmup);
                },
                "the pub-sub registrations to reach node B");
        }

        public async Task DisposeAsync()
        {
            await this.A.StopAsync();
            await this.B.StopAsync();
            await Task.WhenAll(this.systems.Select(s => s.Terminate()));
        }

        private static ClusterOptions Options(string[] seeds)
        {
            var options = new ClusterOptions { Enabled = true, Hostname = "127.0.0.1", Port = 0, MinimumMembers = 3 };
            options.SeedNodes.AddRange(seeds);
            return options;
        }
    }
}
