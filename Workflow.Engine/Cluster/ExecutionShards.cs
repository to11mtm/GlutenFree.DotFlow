// <copyright file="ExecutionShards.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

using System.Globalization;
using Akka.Actor;
using Akka.Cluster;
using Akka.Cluster.Sharding;
using Workflow.Engine.Messages;

/// <summary>Phase 4.4 — names and ids of the execution shard region.</summary>
public static class ExecutionShards
{
    /// <summary>The sharding type name; the entity id is the execution id.</summary>
    public const string TypeName = "execution";

    /// <summary>
    /// How many shards the execution ids are spread over. <b>Never change this in a running cluster</b>:
    /// the shard of an execution id would change, so a status or cancel request would reach a
    /// different entity than the one running the execution. Changing it needs a full cluster stop.
    /// </summary>
    public const int NumberOfShards = 100;

    /// <summary>The entity id of an execution.</summary>
    /// <param name="executionId">The execution id.</param>
    /// <returns>The id in "N" format.</returns>
    public static string EntityId(Guid executionId) => executionId.ToString("N", CultureInfo.InvariantCulture);

    /// <summary>The shard of an execution; the same on every node and in every process.</summary>
    /// <param name="executionId">The execution id.</param>
    /// <returns>The shard id.</returns>
    public static string ShardId(Guid executionId)
    {
        // FNV-1a over the id's bytes: Guid.GetHashCode and string hash codes are not a contract across runtimes.
        var hash = 2166136261u;
        foreach (var b in executionId.ToByteArray())
        {
            hash = (hash ^ b) * 16777619u;
        }

        return (hash % NumberOfShards).ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>Routes execution messages to the entity (and shard) of their execution id.</summary>
public sealed class ExecutionMessageExtractor : IMessageExtractor
{
    /// <inheritdoc/>
    public string? EntityId(object message) => message switch
    {
        PlaceExecution m => ExecutionShards.EntityId(m.ExecutionId),
        GetWorkflowStatus m => ExecutionShards.EntityId(m.ExecutionId),
        CancelExecution m => ExecutionShards.EntityId(m.ExecutionId),
        RecoverExecution m => ExecutionShards.EntityId(m.ExecutionId),
        WakeExecution m => ExecutionShards.EntityId(m.ExecutionId),
        WaitAnswered m => ExecutionShards.EntityId(m.ExecutionId),
        _ => null,
    };

    /// <inheritdoc/>
    public object? EntityMessage(object message) => message;

    /// <inheritdoc/>
    public string? ShardId(object message) => message switch
    {
        PlaceExecution m => ExecutionShards.ShardId(m.ExecutionId),
        GetWorkflowStatus m => ExecutionShards.ShardId(m.ExecutionId),
        CancelExecution m => ExecutionShards.ShardId(m.ExecutionId),
        RecoverExecution m => ExecutionShards.ShardId(m.ExecutionId),
        WakeExecution m => ExecutionShards.ShardId(m.ExecutionId),
        WaitAnswered m => ExecutionShards.ShardId(m.ExecutionId),
        _ => null,
    };

    /// <inheritdoc/>
    public string ShardId(string entityId, object? messageHint = null)
        => ExecutionShards.ShardId(Guid.ParseExact(entityId, "N"));
}

/// <summary>The owner string written to ownership rows.</summary>
public static class ExecutionOwner
{
    /// <summary>The owner of a row whose entity stopped while the run was unfinished; recovery picks it up.</summary>
    public const string Released = "released";

    /// <summary>Formats a node as <c>host:port#uid</c>. The uid makes a restarted process a different owner.</summary>
    /// <param name="node">The cluster node's unique address.</param>
    /// <returns>The owner string.</returns>
    public static string For(UniqueAddress node)
        => string.Create(CultureInfo.InvariantCulture, $"{node.Address.Host}:{node.Address.Port}#{node.Uid}");
}

/// <summary>The handle the <see cref="Actors.WorkflowSupervisor"/> finds in DI to place runs through the cluster.</summary>
public sealed class ExecutionRegionHandle
{
    /// <summary>Initializes a new instance of the <see cref="ExecutionRegionHandle"/> class.</summary>
    /// <param name="region">The shard region (or proxy) of executions.</param>
    public ExecutionRegionHandle(IActorRef region)
    {
        this.Region = region;
    }

    /// <summary>Gets the execution shard region (a proxy on nodes without the worker role).</summary>
    public IActorRef Region { get; }
}
