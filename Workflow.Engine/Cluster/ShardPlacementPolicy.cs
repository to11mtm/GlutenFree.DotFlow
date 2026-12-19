// <copyright file="ShardPlacementPolicy.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

/// <summary>One region and the shards it hosts, as the coordinator sees them.</summary>
/// <param name="Region">A stable name for the region (its node address).</param>
/// <param name="Shards">The shard ids allocated to it.</param>
public sealed record RegionShards(string Region, IReadOnlyList<string> Shards);

/// <summary>
/// Phase 4.4 — where shards go. Pure, so it is unit tested without a cluster. New shards go to the
/// region with the fewest shards. Rebalancing may only move shards that hold <b>no entities</b>:
/// an entity is a run, and moving its shard would stop it.
/// </summary>
public static class ShardPlacementPolicy
{
    /// <summary>The most shards moved in one rebalance round.</summary>
    public const int MaxShardsPerRound = 3;

    /// <summary>Picks the region for a new shard: the one with the fewest shards (ties: lowest name).</summary>
    /// <param name="regions">The regions that can take a shard.</param>
    /// <returns>The chosen region's name, or <c>null</c> when there is none.</returns>
    public static string? ChooseRegionForNewShard(IReadOnlyList<RegionShards> regions)
    {
        ArgumentNullException.ThrowIfNull(regions);
        return regions
            .OrderBy(r => r.Shards.Count)
            .ThenBy(r => r.Region, StringComparer.Ordinal)
            .Select(r => r.Region)
            .FirstOrDefault();
    }

    /// <summary>Picks shards to move from the busiest region to the emptiest, never one with a live entity.</summary>
    /// <param name="regions">The regions and their shards.</param>
    /// <param name="entityCounts">
    /// Live entities per shard from <c>GetClusterShardingStats</c>, or <c>null</c> when the stats are
    /// incomplete: then nothing moves. A shard missing from the map is unknown and never moves.
    /// </param>
    /// <param name="rebalanceInProgress">Shards already being moved; then nothing else moves.</param>
    /// <returns>The shard ids to move (empty when none should).</returns>
    public static IReadOnlyList<string> ShardsToRebalance(
        IReadOnlyList<RegionShards> regions,
        IReadOnlyDictionary<string, int>? entityCounts,
        IReadOnlyCollection<string> rebalanceInProgress)
    {
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(rebalanceInProgress);
        if (entityCounts is null || rebalanceInProgress.Count > 0 || regions.Count < 2)
        {
            return Array.Empty<string>();
        }

        var most = regions.OrderByDescending(r => r.Shards.Count).ThenBy(r => r.Region, StringComparer.Ordinal).First();
        var least = regions.OrderBy(r => r.Shards.Count).ThenBy(r => r.Region, StringComparer.Ordinal).First();
        var surplus = (most.Shards.Count - least.Shards.Count) / 2;
        if (surplus < 1)
        {
            return Array.Empty<string>();
        }

        return most.Shards
            .Where(s => entityCounts.TryGetValue(s, out var count) && count == 0)
            .OrderBy(s => s, StringComparer.Ordinal)
            .Take(Math.Min(surplus, MaxShardsPerRound))
            .ToArray();
    }
}
