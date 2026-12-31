// <copyright file="ClusterSelfRemovalWatcher.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Cluster;

using Akka.Actor;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// Phase 4.4 — when the split-brain resolver downs this node (or the cluster removes it), the node's runs are
/// recovered elsewhere, so this process must not carry on: it stops the host and lets the orchestrator
/// restart it. A normal host shutdown also ends with this node leaving the cluster; that is not an error
/// and does nothing here.
/// </summary>
public sealed class ClusterSelfRemovalWatcher
{
    /// <summary>Initializes a new instance of the <see cref="ClusterSelfRemovalWatcher"/> class and starts watching.</summary>
    /// <param name="system">The clustered system.</param>
    /// <param name="lifetime">The host lifetime.</param>
    /// <param name="logger">The logger.</param>
    public ClusterSelfRemovalWatcher(ActorSystem system, IHostApplicationLifetime lifetime, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(logger);

        Akka.Cluster.Cluster.Get(system).RegisterOnMemberRemoved(() =>
        {
            if (lifetime.ApplicationStopping.IsCancellationRequested)
            {
                return;
            }

            logger.LogCritical("This node was removed from the cluster (downed by the split-brain resolver). Stopping the host so it is restarted.");
            lifetime.StopApplication();
        });
    }
}
