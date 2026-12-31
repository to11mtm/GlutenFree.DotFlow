// <copyright file="ClusterExecutionHostedService.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Cluster;

using Akka.Actor;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Workflow.Api.Security;
using Workflow.Engine.Cluster;
using Workflow.Persistence.Abstractions;

/// <summary>
/// Phase 4.4 — at host start of a clustered node: checks persistence and key storage (refusing to start
/// when clustering can't work), starts the execution shard region and the recovery singleton, and makes a
/// downed node stop its host.
/// </summary>
public sealed class ClusterExecutionHostedService : IHostedService
{
    private readonly IServiceProvider services;
    private readonly IHostApplicationLifetime lifetime;
    private readonly ILogger logger;

    /// <summary>Initializes a new instance of the <see cref="ClusterExecutionHostedService"/> class.</summary>
    /// <param name="services">The root services.</param>
    /// <param name="lifetime">The host lifetime.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    public ClusterExecutionHostedService(IServiceProvider services, IHostApplicationLifetime lifetime, ILoggerFactory loggerFactory)
    {
        this.services = services;
        this.lifetime = lifetime;
        this.logger = loggerFactory.CreateLogger("Workflow.Cluster");
    }

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var provider = this.services.GetService<IPersistenceProvider>();
        var errors = ClusterStartupChecks.Errors(provider);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Clustering can't start:" + Environment.NewLine + string.Join(Environment.NewLine, errors));
        }

        foreach (var warning in ClusterStartupChecks.Warnings(provider, this.services.GetService<DataProtectionKeyStatus>()))
        {
            this.logger.LogWarning("{Warning}", warning);
        }

        _ = this.services.GetRequiredService<ExecutionRegionHandle>();
        _ = new ClusterSelfRemovalWatcher(this.services.GetRequiredService<ActorSystem>(), this.lifetime, this.logger);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
