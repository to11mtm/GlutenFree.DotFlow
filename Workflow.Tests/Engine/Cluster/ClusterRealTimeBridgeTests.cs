// <copyright file="ClusterRealTimeBridgeTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using Akka.Actor;
using Akka.Cluster;
using Akka.Cluster.Tools.PublishSubscribe;
using FluentAssertions;
using LanguageExt;
using Workflow.Api.RealTime;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Xunit;

/// <summary>Phase 4.4 — the bridge on one node: off by default, safe when publishing fails, and its workflow-id cache doesn't grow forever.</summary>
[Collection(ClusterCollection.Name)]
public sealed class ClusterRealTimeBridgeTests
{
    [Fact]
    public async Task WithClusteringOff_NoPubSubIsStarted_AndEventsStillReachLocalClients()
    {
        var system = ActorSystem.Create("bridge-off-" + Guid.NewGuid().ToString("N"));
        var node = new BridgeNode(system, clustered: false);
        try
        {
            await node.StartAsync();
            var id = Guid.NewGuid();

            node.Publish(new WorkflowCompleted(id, default, TimeSpan.Zero));
            await Wait.UntilAsync(() => node.Hub.For(id).Count == 1, "the local delivery");

            node.Bridge.PublishedCount.Should().Be(0);
            await FluentActions.Awaiting(() => system.ActorSelection("/system/distributedPubSubMediator").ResolveOne(TimeSpan.FromSeconds(1)))
                .Should().ThrowAsync<ActorNotFoundException>(because: "no pub-sub mediator may exist when clustering is off");
            await FluentActions.Awaiting(() => system.ActorSelection("/user/" + ExecutionEventBridge.ReceiverName).ResolveOne(TimeSpan.FromSeconds(1)))
                .Should().ThrowAsync<ActorNotFoundException>(because: "the remote receiver must not exist when clustering is off");
        }
        finally
        {
            await node.StopAsync();
            await system.Terminate();
        }
    }

    [Fact]
    public async Task APublishThatGoesNowhere_NeverBreaksLocalDelivery()
    {
        var options = new ClusterOptions { Enabled = true, Hostname = "127.0.0.1", Port = 0, MinimumMembers = 1 };
        var system = ActorSystem.Create(ClusterOptions.SystemName, ClusterHocon.Build(options));
        var cluster = Akka.Cluster.Cluster.Get(system);
        cluster.Join(cluster.SelfAddress);
        var node = new BridgeNode(system, clustered: true);
        try
        {
            await Wait.UntilAsync(() => cluster.State.Members.Any(m => m.Status == MemberStatus.Up), "the node to be Up");
            await node.StartAsync();
            await DistributedPubSub.Get(system).Mediator.GracefulStop(TimeSpan.FromSeconds(10));
            var id = Guid.NewGuid();

            node.Publish(new ExecutionStateChanged(id, ExecutionState.Pending, ExecutionState.Running, DateTimeOffset.UtcNow));
            node.Publish(new NodeExecutionCompleted("n1", default, id, TimeSpan.Zero));
            node.Publish(new WorkflowCompleted(id, default, TimeSpan.Zero));

            await Wait.UntilAsync(() => node.Hub.For(id).Count == 3, "the local deliveries");
            node.Hub.For(id).Select(d => d.Method).Should().Equal("ExecutionStarted", "NodeCompleted", "ExecutionCompleted");
        }
        finally
        {
            await node.StopAsync();
            await system.Terminate();
        }
    }

    [Fact]
    public async Task TheWorkflowIdCache_DropsARun_AfterItsTerminalEvent_AndKeepsItForStragglers()
    {
        var system = ActorSystem.Create("bridge-cache-" + Guid.NewGuid().ToString("N"));
        var clock = new ManualTimeProvider();
        var node = new BridgeNode(system, clustered: false, clock);
        var (x, y, z, never) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        foreach (var id in new[] { x, y, z, never })
        {
            node.Knows(id, Guid.NewGuid());
        }

        try
        {
            await node.StartAsync();

            node.Publish(new ExecutionStateChanged(x, ExecutionState.Pending, ExecutionState.Running, clock.GetUtcNow()));
            node.Publish(new ExecutionStateChanged(never, ExecutionState.Pending, ExecutionState.Running, clock.GetUtcNow()));
            node.Publish(new WorkflowCompleted(x, default, TimeSpan.Zero));
            await Wait.UntilAsync(() => node.Hub.For(x).Count == 2, "x started and completed");
            node.Bridge.CachedExecutionCount.Should().Be(2);

            // A straggler right after the terminal event still finds the workflow, without another database read~
            var reads = node.HistoryReads;
            node.Publish(new NodeStateChanged("late", x, NodeExecutionState.Pending, NodeExecutionState.Running, clock.GetUtcNow()));
            await Wait.UntilAsync(() => node.Hub.For(x).Count == 3, "the late event");
            node.HistoryReads.Should().Be(reads);

            // Past the grace, the next run's terminal event sweeps x out; the run that never ended stays until it has been idle for an hour~
            clock.Advance(TimeSpan.FromSeconds(31));
            node.Publish(new WorkflowCompleted(y, default, TimeSpan.Zero));
            await Wait.UntilAsync(() => node.Hub.For(y).Count == 1, "y completed");
            node.Bridge.CachedExecutionCount.Should().Be(2, because: "x is gone; y (in its grace) and the unfinished run remain");

            clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
            node.Publish(new WorkflowCompleted(z, default, TimeSpan.Zero));
            await Wait.UntilAsync(() => node.Hub.For(z).Count == 1, "z completed");
            node.Bridge.CachedExecutionCount.Should().Be(1, because: "only z, in its grace, remains");
        }
        finally
        {
            await node.StopAsync();
            await system.Terminate();
        }
    }
}
