// <copyright file="ClusterOptions.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

using System.Text.RegularExpressions;
using Akka.Actor;

/// <summary>
/// Phase 4.4.0 — the <c>Cluster</c> configuration section. Clustering is off by default; with it off
/// the ActorSystem is created exactly as it was before clustering existed.
/// </summary>
public sealed partial class ClusterOptions
{
    /// <summary>The configuration section name.</summary>
    public const string SectionName = "Cluster";

    /// <summary>The ActorSystem name every member must share (it is part of every seed address).</summary>
    public const string SystemName = "dotflow";

    /// <summary>The role of a node that serves the HTTP API.</summary>
    public const string ApiRole = "api";

    /// <summary>The role of a node that executes workflows.</summary>
    public const string WorkerRole = "worker";

    /// <summary>The smallest cluster that keeps a majority through a single failure or split.</summary>
    public const int HighAvailabilityMinimum = 3;

    /// <summary>Gets or sets a value indicating whether this node joins a cluster.</summary>
    public bool Enabled { get; set; }

    /// <summary>Gets or sets the interface/name this node binds and advertises.</summary>
    public string? Hostname { get; set; }

    /// <summary>Gets or sets the remoting TCP port.</summary>
    public int Port { get; set; } = 4053;

    /// <summary>Gets or sets the name other members use to reach this node when it differs from <see cref="Hostname"/> (NAT, containers).</summary>
    public string? PublicHostname { get; set; }

    /// <summary>Gets or sets the seed node addresses, e.g. <c>akka.tcp://dotflow@node1:4053</c>.</summary>
    public List<string> SeedNodes { get; set; } = new();

    /// <summary>
    /// Gets or sets this node's roles. Left empty (the configuration binder appends to a pre-filled list, so
    /// the default can't live here), the node has both roles so the topology can split later.
    /// </summary>
    public List<string> Roles { get; set; } = new();

    /// <summary>Gets the roles this node actually gets: <see cref="Roles"/>, or both defaults when none are configured.</summary>
    public IReadOnlyList<string> EffectiveRoles => this.Roles is { Count: > 0 } ? this.Roles : new[] { ApiRole, WorkerRole };

    /// <summary>Gets or sets how many members must be present before any becomes Up.</summary>
    public int MinimumMembers { get; set; } = HighAvailabilityMinimum;

    /// <summary>
    /// Gets or sets how long (seconds) a stopping node waits for the runs executing on it to finish before it
    /// leaves the cluster; 0 skips the wait. Runs still unfinished then are failed or resumed by another node.
    /// </summary>
    public int DrainTimeoutSeconds { get; set; } = 30;

    /// <summary>Gets <see cref="DrainTimeoutSeconds"/> as a time span.</summary>
    public TimeSpan DrainTimeout => TimeSpan.FromSeconds(Math.Max(0, this.DrainTimeoutSeconds));

    /// <summary>Returns every problem with these options; empty when they are usable (or clustering is off).</summary>
    /// <returns>The error messages.</returns>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!this.Enabled)
        {
            return errors;
        }

        if (string.IsNullOrWhiteSpace(this.Hostname))
        {
            errors.Add($"{SectionName}:Hostname is required when clustering is enabled.");
        }
        else if (!HostPattern().IsMatch(this.Hostname))
        {
            errors.Add($"{SectionName}:Hostname '{this.Hostname}' is not a valid host name or IP address.");
        }

        if (!string.IsNullOrWhiteSpace(this.PublicHostname) && !HostPattern().IsMatch(this.PublicHostname))
        {
            errors.Add($"{SectionName}:PublicHostname '{this.PublicHostname}' is not a valid host name or IP address.");
        }

        if (this.Port is < 1 or > 65535)
        {
            errors.Add($"{SectionName}:Port {this.Port} must be between 1 and 65535.");
        }

        if (this.SeedNodes is not { Count: > 0 })
        {
            errors.Add($"{SectionName}:SeedNodes needs at least one address when clustering is enabled.");
        }
        else
        {
            foreach (var seed in this.SeedNodes)
            {
                var problem = ValidateSeed(seed);
                if (problem is not null)
                {
                    errors.Add(problem);
                }
            }
        }

        foreach (var role in this.EffectiveRoles.Where(r => string.IsNullOrWhiteSpace(r) || !RolePattern().IsMatch(r)))
        {
            errors.Add($"{SectionName}:Roles entry '{role}' may only contain letters, digits, '-', '_' and '.'.");
        }

        if (this.MinimumMembers < 1)
        {
            errors.Add($"{SectionName}:MinimumMembers must be at least 1.");
        }

        if (this.DrainTimeoutSeconds < 0)
        {
            errors.Add($"{SectionName}:DrainTimeoutSeconds must be 0 or more.");
        }

        return errors;
    }

    /// <summary>Throws when <see cref="Validate"/> finds any problem.</summary>
    /// <exception cref="InvalidOperationException">The options are unusable; the message lists every problem.</exception>
    public void ThrowIfInvalid()
    {
        var errors = this.Validate();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Invalid cluster configuration:" + Environment.NewLine + string.Join(Environment.NewLine, errors));
        }
    }

    /// <summary>Returns the startup warnings for a valid, enabled configuration; empty otherwise.</summary>
    /// <returns>The warning messages.</returns>
    public IReadOnlyList<string> GetWarnings()
    {
        var warnings = new List<string>();
        if (!this.Enabled)
        {
            return warnings;
        }

        var seeds = this.SeedNodes?.Count ?? 0;
        if (this.MinimumMembers < HighAvailabilityMinimum || seeds < HighAvailabilityMinimum)
        {
            warnings.Add(
                $"Clustering is enabled with fewer than {HighAvailabilityMinimum} configured members "
                + $"({seeds} seed node(s), MinimumMembers={this.MinimumMembers}). "
                + "Fewer than 3 nodes is unsupported for high availability: with the keep-majority split-brain "
                + "resolver a 1-1 split has no majority, so both halves can be downed.");
        }

        return warnings;
    }

    private static string? ValidateSeed(string? seed)
    {
        if (string.IsNullOrWhiteSpace(seed) || !Address.TryParse(seed, out var address))
        {
            return $"{SectionName}:SeedNodes entry '{seed}' is not a valid address (expected akka.tcp://{SystemName}@host:port).";
        }

        if (!string.Equals(address.System, SystemName, StringComparison.Ordinal))
        {
            return $"{SectionName}:SeedNodes entry '{seed}' uses system name '{address.System}' but this node runs '{SystemName}'.";
        }

        if (string.IsNullOrEmpty(address.Host) || address.Port is not > 0 || !HostPattern().IsMatch(address.Host))
        {
            return $"{SectionName}:SeedNodes entry '{seed}' needs a host and a port.";
        }

        return string.Equals(address.Protocol, "akka.tcp", StringComparison.Ordinal)
            ? null
            : $"{SectionName}:SeedNodes entry '{seed}' must use the akka.tcp protocol.";
    }

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9.\-_]*[A-Za-z0-9])?$|^\[?[0-9A-Fa-f:.]+\]?$")]
    private static partial Regex HostPattern();

    [GeneratedRegex(@"^[A-Za-z0-9._\-]+$")]
    private static partial Regex RolePattern();
}