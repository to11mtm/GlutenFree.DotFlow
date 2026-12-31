// <copyright file="ExecutionShardPolicyTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using FluentAssertions;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Xunit;

/// <summary>Phase 4.4 — the pure placement decisions, shard ids and ownership strings.</summary>
public sealed class ExecutionShardPolicyTests
{
    private static RegionShards Region(string name, params string[] shards) => new(name, shards);

    [Fact]
    public void ANewShard_GoesToTheRegionWithTheFewestShards()
    {
        var regions = new[] { Region("a", "1", "2", "3"), Region("b", "4"), Region("c", "5", "6") };

        ShardPlacementPolicy.ChooseRegionForNewShard(regions).Should().Be("b");
    }

    [Fact]
    public void ANewShard_TieBreaksByName_AndIsNullWithNoRegions()
    {
        ShardPlacementPolicy.ChooseRegionForNewShard(new[] { Region("z"), Region("m") }).Should().Be("m");
        ShardPlacementPolicy.ChooseRegionForNewShard(Array.Empty<RegionShards>()).Should().BeNull();
    }

    [Fact]
    public void Rebalance_MovesOnlyShardsWithNoEntities()
    {
        var regions = new[] { Region("busy", "1", "2", "3", "4", "5", "6"), Region("idle") };
        var counts = new Dictionary<string, int> { ["1"] = 3, ["2"] = 0, ["3"] = 1, ["4"] = 0, ["5"] = 2, ["6"] = 0 };

        var moves = ShardPlacementPolicy.ShardsToRebalance(regions, counts, Array.Empty<string>());

        moves.Should().OnlyContain(s => counts[s] == 0);
        moves.Should().NotBeEmpty();
        moves.Should().HaveCountLessThanOrEqualTo(ShardPlacementPolicy.MaxShardsPerRound);
    }

    [Fact]
    public void Rebalance_MovesNothing_WhenEveryShardHasAnEntity()
    {
        var regions = new[] { Region("busy", "1", "2", "3", "4"), Region("idle") };
        var counts = new Dictionary<string, int> { ["1"] = 1, ["2"] = 1, ["3"] = 5, ["4"] = 1 };

        ShardPlacementPolicy.ShardsToRebalance(regions, counts, Array.Empty<string>()).Should().BeEmpty();
    }

    [Fact]
    public void Rebalance_MovesNothing_WhenTheStatsAreIncomplete()
    {
        var regions = new[] { Region("busy", "1", "2", "3", "4"), Region("idle") };

        ShardPlacementPolicy.ShardsToRebalance(regions, null, Array.Empty<string>()).Should().BeEmpty(because: "no stats at all");
        ShardPlacementPolicy.ShardsToRebalance(regions, new Dictionary<string, int> { ["1"] = 0 }, Array.Empty<string>())
            .Should().Equal("1").And.NotContain(new[] { "2", "3", "4" }, because: "a shard missing from the stats is unknown, not empty");
    }

    [Fact]
    public void Rebalance_MovesNothing_WhileAnotherRebalanceIsRunning_OrWhenBalanced()
    {
        var empty = new Dictionary<string, int> { ["1"] = 0, ["2"] = 0, ["3"] = 0 };

        ShardPlacementPolicy.ShardsToRebalance(new[] { Region("a", "1", "2", "3"), Region("b") }, empty, new[] { "9" }).Should().BeEmpty();
        ShardPlacementPolicy.ShardsToRebalance(new[] { Region("a", "1", "2"), Region("b", "3") }, empty, Array.Empty<string>()).Should().BeEmpty();
        ShardPlacementPolicy.ShardsToRebalance(new[] { Region("a", "1") }, empty, Array.Empty<string>()).Should().BeEmpty();
    }

    [Fact]
    public void TheShardOfAnExecution_IsStable_AndWithinTheFixedRange()
    {
        var id = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

        ExecutionShards.ShardId(id).Should().Be(ExecutionShards.ShardId(id));
        ExecutionShards.ShardId(id).Should().Be("18", because: "the shard of an id must never change between releases");
        for (var i = 0; i < 500; i++)
        {
            int.Parse(ExecutionShards.ShardId(Guid.NewGuid())).Should().BeInRange(0, ExecutionShards.NumberOfShards - 1);
        }
    }

    [Fact]
    public void TheExtractor_RoutesEveryExecutionMessageByItsId()
    {
        var id = Guid.NewGuid();
        var extractor = new ExecutionMessageExtractor();

        foreach (var message in new object[] { new GetWorkflowStatus(id), new CancelExecution(id), new RecoverExecution(id, "x") })
        {
            extractor.EntityId(message).Should().Be(ExecutionShards.EntityId(id));
            extractor.ShardId(message).Should().Be(ExecutionShards.ShardId(id));
            extractor.ShardId(ExecutionShards.EntityId(id)).Should().Be(ExecutionShards.ShardId(id));
        }

        extractor.EntityId("something else").Should().BeNull();
    }

    [Fact]
    public void TheOrphanTracker_TreatsReleasedAsDueAtOnce_AndAGoneOwnerOnlyAfterTheMargin()
    {
        var t0 = DateTimeOffset.UtcNow;
        var margin = TimeSpan.FromSeconds(20);
        var tracker = new OrphanTracker();
        var released = Row(ExecutionOwner.Released);
        var gone = Row("gone:1#1");
        var alive = Row("alive:2#2");
        var rows = new[] { released, gone, alive };
        var members = new HashSet<string> { "alive:2#2" };

        tracker.Due(rows, members, t0, margin).Should().Equal(released);
        tracker.Due(rows, members, t0 + TimeSpan.FromSeconds(19), margin).Should().Equal(released);
        tracker.Due(rows, members, t0 + margin, margin).Should().Equal(released, gone);
    }

    [Fact]
    public void TheOrphanTracker_CountsFromTheRemoval_NotFromTheFirstScan()
    {
        var t0 = DateTimeOffset.UtcNow;
        var tracker = new OrphanTracker();
        var gone = Row("gone:1#1");
        tracker.MarkRemoved("gone:1#1", t0);

        tracker.Due(new[] { gone }, new HashSet<string>(), t0 + TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)).Should().Equal(gone);
    }

    [Fact]
    public void TheOrphanTracker_IsFullAddressExact_SoARestartedProcessIsAnotherOwner()
    {
        var tracker = new OrphanTracker();
        var row = Row("node:4053#111");
        var now = DateTimeOffset.UtcNow;

        tracker.Due(new[] { row }, new HashSet<string> { "node:4053#222" }, now, TimeSpan.Zero).Should().Equal(row);
        tracker.Due(new[] { row }, new HashSet<string> { "node:4053#111" }, now, TimeSpan.Zero).Should().BeEmpty();
    }

    [Fact]
    public void TheOrphanTracker_ForgetsAnOwnerThatCameBack()
    {
        var t0 = DateTimeOffset.UtcNow;
        var tracker = new OrphanTracker();
        var row = Row("a:1#1");

        tracker.Due(new[] { row }, new HashSet<string>(), t0, TimeSpan.FromSeconds(10)).Should().BeEmpty();
        tracker.Due(new[] { row }, new HashSet<string> { "a:1#1" }, t0 + TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)).Should().BeEmpty();

        // gone again: the clock starts over
        tracker.Due(new[] { row }, new HashSet<string>(), t0 + TimeSpan.FromSeconds(11), TimeSpan.FromSeconds(10)).Should().BeEmpty();
    }

    private static Workflow.Persistence.Abstractions.ExecutionOwnership Row(string owner)
        => new(Guid.NewGuid(), Guid.NewGuid(), owner, false, 0, null);
}
