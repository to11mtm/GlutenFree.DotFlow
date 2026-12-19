// <copyright file="ExecutionShardAllocationStrategy.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

using System.Collections.Immutable;
using Akka.Actor;
using Akka.Cluster.Sharding;

/// <summary>
/// Phase 4.4 — the allocation strategy of the execution region: new shards go to the worker with
/// the fewest shards, and a rebalance moves only shards that have no entities (a moved shard stops
/// its entities, and an entity is a run). The decisions are in <see cref="ShardPlacementPolicy"/>.
/// </summary>
public sealed class ExecutionShardAllocationStrategy : IShardAllocationStrategy, IActorSystemDependentAllocationStrategy
{
    private readonly TimeSpan statsTimeout;
    private ActorSystem? system;

    /// <summary>Initializes a new instance of the <see cref="ExecutionShardAllocationStrategy"/> class.</summary>
    /// <param name="statsTimeout">How long to wait for the sharding stats before not moving anything.</param>
    public ExecutionShardAllocationStrategy(TimeSpan? statsTimeout = null)
    {
        this.statsTimeout = statsTimeout ?? TimeSpan.FromSeconds(3);
    }

    /// <inheritdoc/>
    public void Start(ActorSystem system)
    {
        this.system = system;
    }

    /// <inheritdoc/>
    public Task<IActorRef> AllocateShard(
        IActorRef requester,
        string shardId,
        IImmutableDictionary<IActorRef, IImmutableList<string>> currentShardAllocations)
    {
        var regions = currentShardAllocations.Select(kv => (Ref: kv.Key, Load: new RegionShards(this.NameOf(kv.Key), kv.Value))).ToArray();
        var chosen = ShardPlacementPolicy.ChooseRegionForNewShard(regions.Select(r => r.Load).ToArray());
        var region = regions.Where(r => r.Load.Region == chosen).Select(r => r.Ref).FirstOrDefault() ?? requester;
        return Task.FromResult(region);
    }

    /// <inheritdoc/>
    public async Task<IImmutableSet<string>> Rebalance(
        IImmutableDictionary<IActorRef, IImmutableList<string>> currentShardAllocations,
        IImmutableSet<string> rebalanceInProgress)
    {
        if (this.system is null || rebalanceInProgress.Count > 0 || currentShardAllocations.Count < 2)
        {
            return ImmutableHashSet<string>.Empty;
        }

        var regions = currentShardAllocations.Select(kv => new RegionShards(this.NameOf(kv.Key), kv.Value)).ToArray();
        IReadOnlyDictionary<string, int>? counts;
        try
        {
            var local = ClusterSharding.Get(this.system).ShardRegion(ExecutionShards.TypeName);
            var stats = await local.Ask<ClusterShardingStats>(new GetClusterShardingStats(this.statsTimeout), this.statsTimeout + TimeSpan.FromSeconds(2))
                .ConfigureAwait(false);
            counts = EntityCounts(stats, regions.Select(r => r.Region));
        }
        catch (Exception)
        {
            // No stats, no move: a shard is only moved on proof that it is empty.
            return ImmutableHashSet<string>.Empty;
        }

        var moves = ShardPlacementPolicy.ShardsToRebalance(regions, counts, rebalanceInProgress);
        return moves.ToImmutableHashSet();
    }

    /// <summary>Flattens the stats to entity counts per shard, or <c>null</c> when any region is missing or reported a failure.</summary>
    /// <param name="stats">The cluster-wide stats.</param>
    /// <param name="expectedRegions">The regions that must have answered.</param>
    /// <returns>The counts, or <c>null</c> when incomplete.</returns>
    public static IReadOnlyDictionary<string, int>? EntityCounts(ClusterShardingStats stats, IEnumerable<string> expectedRegions)
    {
        var byRegion = stats.Regions.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value, StringComparer.Ordinal);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var region in expectedRegions)
        {
            if (!byRegion.TryGetValue(region, out var regionStats) || regionStats.Failed.Count > 0)
            {
                return null;
            }

            foreach (var (shard, count) in regionStats.Stats)
            {
                counts[shard] = count;
            }
        }

        return counts;
    }

    private string NameOf(IActorRef region)
    {
        var address = region.Path.Address;
        if (address.HasGlobalScope)
        {
            return address.ToString();
        }

        return this.system is null ? region.Path.ToString() : Akka.Cluster.Cluster.Get(this.system).SelfAddress.ToString();
    }
}
