// <copyright file="ClusterHocon.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

using System.Globalization;
using System.Text;
using Akka.Configuration;
using Workflow.Engine.Serialization;

/// <summary>
/// Phase 4.4.0 — builds the ActorSystem HOCON for a clustered node: the cluster provider, classic
/// DotNetty TCP remoting (Artery is experimental upstream and not for production), seed nodes and
/// roles, the split-brain resolver with keep-majority set explicitly, and the MessagePack
/// serializer bindings. Only used when <see cref="ClusterOptions.Enabled"/> is true.
/// </summary>
public static class ClusterHocon
{
    /// <summary>How long the membership must be stable before the resolver acts on a partition.</summary>
    public const string SplitBrainStableAfter = "20s";

    /// <summary>How long a shard waits for its entities to stop during a handoff before they are stopped forcibly.</summary>
    public const string HandoffTimeout = "15s";

    /// <summary>
    /// How long CoordinatedShutdown waits for the shard regions to hand off (Akka's default is 10s, less than a
    /// handoff may take): longer than <see cref="HandoffTimeout"/>, so a slow handoff is forced, not abandoned.
    /// </summary>
    public const string ShardHandoffPhaseTimeout = "20s";

    /// <summary>Builds the full configuration for <paramref name="options"/>.</summary>
    /// <param name="options">The cluster options; validate them first.</param>
    /// <returns>The cluster configuration with the serialization configuration as fallback.</returns>
    public static Config Build(ClusterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return ConfigurationFactory.ParseString(BuildString(options))
            .WithFallback(ConfigurationFactory.ParseString(MsgPack2Setup.GetSerializationHocon()));
    }

    /// <summary>Builds the cluster HOCON text (without the serialization part).</summary>
    /// <param name="options">The cluster options; validate them first.</param>
    /// <returns>The HOCON text.</returns>
    public static string BuildString(ClusterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // Every value that comes from configuration goes through Quote: validation limits what is
        // accepted, and Quote refuses anything that could end the string or start a new HOCON key.
        var sb = new StringBuilder();
        sb.AppendLine("akka {");
        sb.AppendLine("  actor.provider = cluster");

        // Live events between nodes: started with the system, so gossip that arrives early is understood.
        sb.AppendLine("  extensions = [\"Akka.Cluster.Tools.PublishSubscribe.DistributedPubSubExtensionProvider, Akka.Cluster.Tools\"]");
        sb.AppendLine("  remote.dot-netty.tcp {");
        sb.AppendLine("    hostname = " + Quote(options.Hostname ?? string.Empty));
        sb.AppendLine("    port = " + options.Port.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(options.PublicHostname))
        {
            sb.AppendLine("    public-hostname = " + Quote(options.PublicHostname));
        }

        sb.AppendLine("  }");
        sb.AppendLine("  cluster {");
        sb.AppendLine("    seed-nodes = [" + string.Join(", ", options.SeedNodes.Select(Quote)) + "]");
        sb.AppendLine("    roles = [" + string.Join(", ", options.EffectiveRoles.Select(Quote)) + "]");
        sb.AppendLine("    min-nr-of-members = " + options.MinimumMembers.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine("    downing-provider-class = \"Akka.Cluster.SBR.SplitBrainResolverProvider, Akka.Cluster\"");
        sb.AppendLine("    split-brain-resolver {");
        sb.AppendLine("      active-strategy = keep-majority");
        sb.AppendLine("      stable-after = " + SplitBrainStableAfter);
        sb.AppendLine("    }");
        sb.AppendLine("    down-removal-margin = " + SplitBrainStableAfter);

        // Execution placement (docs/architecture/plans/10-clustering.md). Every value is stated here, none left to
        // Akka's defaults: runs are long, so an entity must never be passivated for being idle, and entities are
        // not remembered (a restarted node recovers its runs through the ownership rows, not by restarting entities).
        sb.AppendLine("    sharding {");
        sb.AppendLine("      role = " + Quote(ClusterOptions.WorkerRole));
        sb.AppendLine("      state-store-mode = ddata");
        sb.AppendLine("      remember-entities = off");
        sb.AppendLine("      passivate-idle-entity-after = off");
        sb.AppendLine("      distributed-data.durable.keys = []");

        // Entities stop in moments (they release their rows and stop their executor); a shard that takes longer
        // than this to hand off is forced. The shutdown phase that waits for the handoff must outlast it.
        sb.AppendLine("      handoff-timeout = " + HandoffTimeout);
        sb.AppendLine("    }");
        sb.AppendLine("  }");

        // The ASP.NET host owns the process lifetime: shutting the actor system down must not
        // call Environment.Exit underneath it.
        sb.AppendLine("  coordinated-shutdown.exit-clr = off");
        sb.AppendLine("  coordinated-shutdown.phases.cluster-sharding-shutdown-region.timeout = " + ShardHandoffPhaseTimeout);
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string Quote(string value)
    {
        foreach (var c in value)
        {
            if (char.IsControl(c))
            {
                throw new ArgumentException("Cluster configuration values may not contain control characters.");
            }
        }

        return "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }
}