// <copyright file="LeftBehindRuns.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>Ends the records of runs that nobody will finish, so that every run has an end.</summary>
public static class LeftBehindRuns
{
    /// <summary>The error of a run that was accepted but that no executor ever began.</summary>
    public const string NeverStarted = "The run was accepted but never started. Nothing was executed.";

    /// <summary>The error of a run whose process went away, without clustering.</summary>
    public const string ProcessStopped = "The process stopped before the result was saved. Some steps may have run.";

    /// <summary>How long a run may stay accepted before it counts as never started.</summary>
    public static readonly TimeSpan DefaultPendingLimit = TimeSpan.FromMinutes(5);

    /// <summary>The most runs handled in one call.</summary>
    public const int BatchSize = 200;

    /// <summary>
    /// Fails runs that have been pending for longer than <paramref name="limit"/>. An executor that would still begin
    /// one loses: a run is begun only from pending.
    /// </summary>
    /// <param name="history">The execution history.</param>
    /// <param name="limit">How long a run may be pending.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The runs that were failed.</returns>
    public static async Task<IReadOnlyList<Guid>> FailNeverStartedAsync(IExecutionHistoryRepository history, TimeSpan limit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(history);
        var now = DateTimeOffset.UtcNow;
        var failed = new List<Guid>();
        foreach (var run in await history.GetExecutionsInStateAsync(ExecutionState.Pending, now - limit, BatchSize, ct).ConfigureAwait(false))
        {
            var result = await history
                .EndExecutionAsync(run.ExecutionId, ExecutionState.Failed, now, NeverStarted, onlyFrom: ExecutionState.Pending, ct: ct)
                .ConfigureAwait(false);
            if (result == EndExecutionResult.Ended)
            {
                failed.Add(run.ExecutionId);
            }
        }

        return failed;
    }
}
