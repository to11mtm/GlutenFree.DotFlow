// <copyright file="ExecutionSharding.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

using Akka.Actor;
using Akka.Cluster.Sharding;
using Akka.Cluster.Tools.Singleton;

/// <summary>Phase 4.4 — starts the execution shard region and the recovery coordinator on this node.</summary>
public static class ExecutionSharding
{
    /// <summary>
    /// Starts the region: a real one on worker nodes (plus the recovery singleton), a proxy on the rest.
    /// Call once per ActorSystem, after the cluster provider is configured.
    /// </summary>
    /// <param name="system">The clustered system.</param>
    /// <param name="services">The placement services.</param>
    /// <returns>The handle the supervisor uses.</returns>
    public static ExecutionRegionHandle Start(ActorSystem system, ExecutionPlacementServices services)
    {
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(services);

        var cluster = Akka.Cluster.Cluster.Get(system);
        var sharding = ClusterSharding.Get(system);
        var extractor = new ExecutionMessageExtractor();

        if (!cluster.SelfRoles.Contains(ClusterOptions.WorkerRole))
        {
            return new ExecutionRegionHandle(sharding.StartProxy(ExecutionShards.TypeName, ClusterOptions.WorkerRole, extractor));
        }

        var settings = ClusterShardingSettings.Create(system).WithRole(ClusterOptions.WorkerRole);
        var region = sharding.Start(
            ExecutionShards.TypeName,
            ExecutionEntity.Props(services),
            settings,
            extractor,
            new ExecutionShardAllocationStrategy(),
            PoisonPill.Instance);

        system.ActorOf(
            ClusterSingletonManager.Props(
                RecoveryCoordinator.Props(services, region),
                PoisonPill.Instance,
                ClusterSingletonManagerSettings.Create(system).WithRole(ClusterOptions.WorkerRole)),
            "execution-recovery");

        return new ExecutionRegionHandle(region);
    }
}
