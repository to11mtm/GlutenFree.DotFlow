// <copyright file="ClusterReadinessHealthCheck.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Cluster;

using Akka.Actor;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Workflow.Engine.Cluster;

/// <summary>
/// Phase 4.4.7 (D9) — readiness for a clustered node: ready only while this node's own member status
/// is Up and it can still reach a majority of the members. Joining, Leaving, Exiting, Down and
/// Removed nodes are not ready, so the load balancer stops sending them traffic.
/// </summary>
public sealed class ClusterReadinessHealthCheck : IHealthCheck
{
    private readonly ActorSystem system;

    /// <summary>Initializes a new instance of the <see cref="ClusterReadinessHealthCheck"/> class.</summary>
    /// <param name="system">The actor system.</param>
    public ClusterReadinessHealthCheck(ActorSystem system)
    {
        this.system = system;
    }

    /// <inheritdoc/>
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var status = ClusterStatus.Capture(Akka.Cluster.Cluster.Get(this.system));
            return Task.FromResult(status.Ready
                ? HealthCheckResult.Healthy($"Cluster member is Up ({status.Members.Count} members).")
                : HealthCheckResult.Unhealthy(status.Reason));
        }
        catch (Exception ex)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy("The cluster state is not available.", ex));
        }
    }
}