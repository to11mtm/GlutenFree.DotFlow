// <copyright file="ClusterStatus.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

using Akka.Cluster;

/// <summary>One cluster member as this node sees it.</summary>
/// <param name="Address">The member's address.</param>
/// <param name="Status">The member status (Joining, Up, Leaving, ...).</param>
/// <param name="Roles">The member's roles.</param>
/// <param name="IsSelf">Whether this is the local node.</param>
/// <param name="Reachable">Whether this node's failure detector considers the member reachable.</param>
public sealed record ClusterMemberStatus(string Address, string Status, IReadOnlyList<string> Roles, bool IsSelf, bool Reachable);

/// <summary>A point-in-time view of the cluster from the local node, plus the readiness verdict.</summary>
/// <param name="Self">The local node's address.</param>
/// <param name="SelfStatus">The local node's member status.</param>
/// <param name="Leader">The leader's address, when there is one.</param>
/// <param name="Members">Every member this node knows of.</param>
/// <param name="Unreachable">Addresses of members this node cannot reach.</param>
/// <param name="Ready">Whether this node should receive traffic.</param>
/// <param name="Reason">Why the node is not ready (null when it is).</param>
public sealed record ClusterStatus(
    string Self,
    string SelfStatus,
    string? Leader,
    IReadOnlyList<ClusterMemberStatus> Members,
    IReadOnlyList<string> Unreachable,
    bool Ready,
    string? Reason)
{
    /// <summary>Captures the status of <paramref name="cluster"/> as seen from the local node.</summary>
    /// <param name="cluster">The cluster extension.</param>
    /// <returns>The snapshot.</returns>
    public static ClusterStatus Capture(Akka.Cluster.Cluster cluster)
    {
        ArgumentNullException.ThrowIfNull(cluster);
        var state = cluster.State;
        var self = cluster.SelfMember;
        var unreachable = state.Unreachable.Select(m => m.UniqueAddress).ToHashSet();

        var members = state.Members
            .Select(m => new ClusterMemberStatus(
                m.Address.ToString(),
                m.Status.ToString(),
                m.Roles.OrderBy(r => r, StringComparer.Ordinal).ToArray(),
                m.UniqueAddress.Equals(cluster.SelfUniqueAddress),
                !unreachable.Contains(m.UniqueAddress)))
            .ToArray();

        var (ready, reason) = Evaluate(cluster.IsTerminated, self.Status, members);
        return new ClusterStatus(
            cluster.SelfAddress.ToString(),
            self.Status.ToString(),
            state.Leader?.ToString(),
            members,
            state.Unreachable.Select(m => m.Address.ToString()).ToArray(),
            ready,
            reason);
    }

    /// <summary>Decides readiness: this node is Up and reaches a majority of the live members.</summary>
    /// <param name="terminated">Whether the cluster extension has shut down.</param>
    /// <param name="selfStatus">This node's member status.</param>
    /// <param name="members">The members this node knows of.</param>
    /// <returns>Whether the node is ready, and why not.</returns>
    public static (bool Ready, string? Reason) Evaluate(bool terminated, MemberStatus selfStatus, IReadOnlyList<ClusterMemberStatus> members)
    {
        if (terminated)
        {
            return (false, "The cluster node has shut down.");
        }

        if (selfStatus != MemberStatus.Up)
        {
            return (false, $"This node's cluster status is {selfStatus}, not Up.");
        }

        var counted = members.Where(m => m.Status is not nameof(MemberStatus.Removed) and not nameof(MemberStatus.Down)).ToArray();
        var reachable = counted.Count(m => m.Reachable);
        if (reachable * 2 <= counted.Length)
        {
            return (false, $"This node can reach only {reachable} of {counted.Length} cluster members, which is not a majority.");
        }

        return (true, null);
    }
}