// <copyright file="ClusterHostedService.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Cluster;

using Akka.Actor;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Workflow.Engine.Cluster;

/// <summary>
/// Phase 4.4.0 — a clustered node must join at host start, not whenever something first asks for the
/// ActorSystem, and must leave the cluster when the host stops (CoordinatedShutdown never exits the
/// process itself; the ASP.NET host owns that). Before it leaves, the node drains: it takes no new runs and
/// waits (up to <see cref="ClusterOptions.DrainTimeoutSeconds"/>) for the ones executing on it.
/// </summary>
public sealed class ClusterHostedService : IHostedService
{
    private readonly ActorSystem system;
    private readonly NodeDrain drain;
    private readonly ClusterOptions options;
    private readonly ILogger? logger;

    /// <summary>Initializes a new instance of the <see cref="ClusterHostedService"/> class.</summary>
    /// <param name="system">The actor system; resolving it starts it and joins the cluster.</param>
    /// <param name="drain">This node's drain state.</param>
    /// <param name="options">The cluster options (the drain timeout).</param>
    /// <param name="loggerFactory">The logger factory.</param>
    public ClusterHostedService(ActorSystem system, NodeDrain drain, ClusterOptions options, ILoggerFactory? loggerFactory = null)
    {
        this.system = system;
        this.drain = drain;
        this.options = options;
        this.logger = loggerFactory?.CreateLogger("Workflow.Cluster");
    }

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc/>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Runs still unfinished after the drain are released by their entities when CoordinatedShutdown hands the
        // shards off, and failed or resumed by another node.
        await ClusterDrain.RunAsync(this.system, this.drain, this.options.DrainTimeout, this.logger, cancellationToken).ConfigureAwait(false);
        await CoordinatedShutdown.Get(this.system).Run(CoordinatedShutdown.ClrExitReason.Instance).WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}