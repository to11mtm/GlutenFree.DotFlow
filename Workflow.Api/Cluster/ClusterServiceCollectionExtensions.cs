// <copyright file="ClusterServiceCollectionExtensions.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Cluster;

using Akka.Actor;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Workflow.Engine.Cluster;
using Workflow.Persistence.Abstractions;

/// <summary>Phase 4.4.0 — creates the ActorSystem, clustered or not, from the <c>Cluster</c> section.</summary>
public static class ClusterServiceCollectionExtensions
{
    /// <summary>What the host's shutdown timeout allows after the drain: the cluster leave and shard handoff.</summary>
    public static readonly TimeSpan ShutdownAfterDrain = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Registers the <see cref="ClusterOptions"/> and the <see cref="ActorSystem"/>. With
    /// <c>Cluster:Enabled</c> off the system is created with no configuration, exactly as before.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The app configuration.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    /// <exception cref="InvalidOperationException">Clustering is enabled and the options are invalid.</exception>
    public static IServiceCollection AddDotFlowActorSystem(this IServiceCollection services, IConfiguration configuration)
    {
        var options = new ClusterOptions();
        configuration.GetSection(ClusterOptions.SectionName).Bind(options);
        options.ThrowIfInvalid();
        services.AddSingleton(options);

        services.AddSingleton(sp =>
        {
            if (!options.Enabled)
            {
                return ActorSystem.Create(ClusterOptions.SystemName);
            }

            var logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Workflow.Cluster");
            foreach (var warning in options.GetWarnings())
            {
                logger?.LogWarning("{Warning}", warning);
            }

            return ActorSystem.Create(ClusterOptions.SystemName, ClusterHocon.Build(options));
        });

        if (options.Enabled)
        {
            services.AddSingleton<NodeDrain>();
            services.AddHostedService<ClusterHostedService>();

            // The host's stop must outlast the drain and then the cluster leave, or it cancels them half way.
            services.Configure<HostOptions>(o =>
            {
                var needed = options.DrainTimeout + ShutdownAfterDrain;
                if (o.ShutdownTimeout < needed)
                {
                    o.ShutdownTimeout = needed;
                }
            });
            services.AddSingleton<IExecutionCheckpointProtector, DataProtectionCheckpointProtector>();
            services.AddSingleton(StartExecutionSharding);
            services.AddHostedService<ClusterExecutionHostedService>();
        }

        return services;
    }

    // The supervisor finds this handle in DI; its presence is what switches runs over to the cluster.
    private static ExecutionRegionHandle StartExecutionSharding(IServiceProvider sp)
    {
        var provider = sp.GetRequiredService<IPersistenceProvider>();
        var placement = new ExecutionPlacementServices
        {
            RunWaits = provider.RunWaits,
            Ownership = provider.ExecutionOwnership
                ?? throw new InvalidOperationException("The persistence provider has no execution ownership store."),
            History = provider.ExecutionHistory,
            ServiceProvider = sp,
            ExecutorProps = sp.GetService<ExecutorPropsFactory>() ?? ExecutorPropsFactories.Default,
            Protector = sp.GetRequiredService<IExecutionCheckpointProtector>(),
            Codec = sp.GetService<ExecutionCheckpointCodec>() ?? ExecutionCheckpointCodec.Default,
            Drain = sp.GetRequiredService<NodeDrain>(),
            LoggerFactory = sp.GetService<ILoggerFactory>(),
            Options = sp.GetService<ExecutionPlacementOptions>() ?? new ExecutionPlacementOptions
            {
                PendingLimit = TimeSpan.FromSeconds((sp.GetService<Workflow.Api.Execution.RunCleanupOptions>() ?? new()).PendingLimitSeconds),
            },
        };
        return ExecutionSharding.Start(sp.GetRequiredService<ActorSystem>(), placement);
    }
}
