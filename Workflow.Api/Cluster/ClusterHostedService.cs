// <copyright file="ClusterHostedService.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Cluster;

using Akka.Actor;
using Microsoft.Extensions.Hosting;

/// <summary>
/// Phase 4.4.0 — a clustered node must join at host start, not whenever something first asks for the
/// ActorSystem, and must leave the cluster when the host stops (CoordinatedShutdown never exits the
/// process itself; the ASP.NET host owns that).
/// </summary>
public sealed class ClusterHostedService : IHostedService
{
    private readonly ActorSystem system;

    /// <summary>Initializes a new instance of the <see cref="ClusterHostedService"/> class.</summary>
    /// <param name="system">The actor system; resolving it starts it and joins the cluster.</param>
    public ClusterHostedService(ActorSystem system)
    {
        this.system = system;
    }

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken)
        => CoordinatedShutdown.Get(this.system).Run(CoordinatedShutdown.ClrExitReason.Instance).WaitAsync(cancellationToken);
}