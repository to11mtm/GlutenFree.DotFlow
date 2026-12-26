// <copyright file="RunCleanupOptions.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Execution;

using System;
using Workflow.Engine.Cluster;

/// <summary>Settings of the clean-up of runs that nobody will finish (section <c>RunCleanup</c>).</summary>
public sealed class RunCleanupOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "RunCleanup";

    /// <summary>Gets or sets how long a run may stay accepted but not begun before it is failed as never started.</summary>
    public int PendingLimitSeconds { get; set; } = (int)LeftBehindRuns.DefaultPendingLimit.TotalSeconds;

    /// <summary>
    /// Gets or sets how long this process's claim on the database lasts without renewal (without clustering). After a
    /// crash the next process waits this long before it fails the runs the crashed one left behind.
    /// </summary>
    public int HostLeaseSeconds { get; set; } = 60;

    /// <summary>Throws when a value makes no sense.</summary>
    public void ThrowIfInvalid()
    {
        if (this.PendingLimitSeconds < 1 || this.HostLeaseSeconds < 3)
        {
            throw new InvalidOperationException(
                $"{SectionName}: PendingLimitSeconds must be at least 1 and HostLeaseSeconds at least 3.");
        }
    }
}
