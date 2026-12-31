// <copyright file="ExecutionRebalanceTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using Akka.Actor;
using Akka.Cluster.Sharding;
using FluentAssertions;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Xunit;

/// <summary>Phase 4.4 — a node that joins late gets work, and rebalancing never moves a live run.</summary>
[Collection(ClusterCollection.Name)]
public sealed class ExecutionRebalanceTests : IAsyncLifetime
{
    private ClusterHarness harness = null!;

    public async Task InitializeAsync() => this.harness = await ClusterHarness.CreateAsync();

    public async Task DisposeAsync() => await this.harness.DisposeAsync();

    [Fact]
    public async Task ALateJoiningNode_GetsWork_AndRebalancingNeverMovesALiveRun()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var n2 = await this.harness.AddNodeAsync("n2");
        var live = new List<Guid>();
        for (var i = 0; i < 10; i++)
        {
            live.Add((await this.harness.StartRunAsync(n1)).ExecutionId);
        }

        await ClusterHarness.Eventually(() => live.All(id => this.harness.Executors.ContainsKey(id)));
        var owners = new Dictionary<Guid, string>();
        foreach (var id in live)
        {
            await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id)) is not null);
            owners[id] = (await this.harness.Ownership.GetAsync(id))!.Owner;
        }

        // The third node joins with no shards: several rebalance rounds (1s) all want to move shards to it.
        var n3 = await this.harness.AddNodeAsync("n3");
        await ClusterHarness.StaysFalse(
            () => this.harness.Starts.Count > live.Count || new[] { n1, n2, n3 }.Any(n => n.History.StatusWrites.Any()),
            TimeSpan.FromSeconds(8),
            "a live run must never be moved or restarted by rebalancing");

        var fresh = new List<Guid>();
        for (var i = 0; i < 40; i++)
        {
            fresh.Add((await this.harness.StartRunAsync(n1)).ExecutionId);
        }

        await ClusterHarness.Eventually(() => fresh.All(id => this.harness.Executors.ContainsKey(id)));
        fresh.Count(id => this.harness.Executors[id].Node == n3).Should().BeGreaterThan(0, because: "the late node is given new shards");

        await Task.Delay(3000);
        foreach (var id in live)
        {
            this.harness.Starts.Count(s => s.ExecutionId == id).Should().Be(1);
            (await this.harness.Ownership.GetAsync(id))!.Owner.Should().Be(owners[id]);
            (await this.harness.History.GetExecutionAsync(id))!.State.Should().Be(ExecutionState.Running);
        }

        new[] { n1, n2, n3 }.SelectMany(n => n.History.StatusWrites).Should().BeEmpty();
    }

    [Fact]
    public async Task ShardsWithNoEntities_AreMovedToALateNode()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var n2 = await this.harness.AddNodeAsync("n2");
        var ids = new List<Guid>();
        for (var i = 0; i < 16; i++)
        {
            ids.Add((await this.harness.StartRunAsync(n1)).ExecutionId);
        }

        await ClusterHarness.Eventually(() => ids.All(id => this.harness.Executors.ContainsKey(id)));
        foreach (var id in ids)
        {
            await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id)) is not null);
            this.harness.Executors[id].Actor.Tell(new FakeExecutor.Complete());
        }

        foreach (var id in ids)
        {
            await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(id) is null);
        }

        var n3 = await this.harness.AddNodeAsync("n3");

        await ClusterHarness.Eventually(
            async () =>
            {
                try
                {
                    var stats = await n1.Region.Ask<ClusterShardingStats>(new GetClusterShardingStats(TimeSpan.FromSeconds(3)), TimeSpan.FromSeconds(8));
                    var mine = stats.Regions.FirstOrDefault(r => r.Key.Equals(n3.System.AsCluster().SelfAddress)).Value;
                    return mine is not null && mine.Stats.Count > 0;
                }
                catch (AskTimeoutException)
                {
                    return false;
                }
            },
            60,
            "empty shards are rebalanced to the new node");
    }
}
