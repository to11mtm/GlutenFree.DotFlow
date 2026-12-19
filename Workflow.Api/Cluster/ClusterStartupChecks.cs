// <copyright file="ClusterStartupChecks.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Cluster;

using Workflow.Api.Security;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Sqlite.Repositories;

/// <summary>Phase 4.4 — what a clustered node checks about its persistence and key storage before it takes work.</summary>
public static class ClusterStartupChecks
{
    /// <summary>Problems that make clustering impossible.</summary>
    /// <param name="provider">The persistence provider, or <c>null</c> when none is configured.</param>
    /// <returns>The error messages (empty when fine).</returns>
    public static IReadOnlyList<string> Errors(IPersistenceProvider? provider)
    {
        if (provider is null)
        {
            return new[] { "Clustering is enabled but no persistence provider is configured. Clustering needs one with an execution ownership store (Postgres)." };
        }

        return provider.ExecutionOwnership is null
            ? new[] { $"Clustering is enabled but the '{provider.ProviderName}' persistence provider has no execution ownership store, which clustering needs to place and recover runs. Use a provider that has one (Postgres)." }
            : Array.Empty<string>();
    }

    /// <summary>Setups that work but are unsafe for a real cluster.</summary>
    /// <param name="provider">The persistence provider.</param>
    /// <param name="keys">The Data Protection key storage in force, if known.</param>
    /// <returns>The warnings.</returns>
    public static IReadOnlyList<string> Warnings(IPersistenceProvider? provider, DataProtectionKeyStatus? keys)
    {
        var warnings = new List<string>();
        var sqlite = provider is not null
            && (provider.ExecutionOwnership is SqliteExecutionOwnershipStore
                || string.Equals(provider.ProviderName, "sqlite", StringComparison.OrdinalIgnoreCase));
        if (sqlite)
        {
            warnings.Add(
                "Clustering is enabled with the SQLite persistence provider. SQLite can't be shared between machines: "
                + "every node must run on the same machine and open the same database file. Use Postgres for a real cluster.");
        }

        if (keys is null)
        {
            warnings.Add("Clustering is enabled but the Data Protection key storage is unknown. Checkpoints are encrypted with these keys, so every node must share them.");
        }
        else if (keys.Storage == DataProtectionKeyStorage.Default || keys.Warning is not null)
        {
            warnings.Add(
                "Clustering is enabled but the Data Protection keys are not shared between nodes: " + (keys.Warning ?? keys.Location)
                + " A checkpoint encrypted on one node could not be read by the node that recovers the run.");
        }
        else if (keys.Storage == DataProtectionKeyStorage.Folder)
        {
            warnings.Add($"Clustering is enabled and the Data Protection keys are in the folder '{keys.Location}'. It must be a volume every node mounts; DotFlow can't check that.");
        }
        else if (sqlite)
        {
            warnings.Add("The Data Protection key ring is in the SQLite database, which the nodes share only when they run on one machine.");
        }

        return warnings;
    }
}
