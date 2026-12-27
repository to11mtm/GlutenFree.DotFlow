// <copyright file="ParkedRuns.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>What was found when a parked run was to be taken.</summary>
/// <param name="Ok">Whether the caller has it now.</param>
/// <param name="Row">The ownership row with the checkpoint.</param>
/// <param name="History">The history record.</param>
/// <param name="Error">Why it isn't the caller's although it was parked; it is parked again.</param>
public sealed record TakenRun(bool Ok, ExecutionOwnership? Row, ExecutionRecord? History, Exception? Error);

/// <summary>Taking and cancelling parked runs, the same with and without a cluster.</summary>
public static class ParkedRuns
{
    /// <summary>
    /// Takes a parked run and reads what is needed to continue it. If anything goes wrong on the way the run is put back, and this
    /// doesn't return before that worked (or the caller stops): it may belong to the caller by then without anybody running
    /// it, and nobody looks after the runs of a live server.
    /// </summary>
    /// <param name="waits">The store of waits.</param>
    /// <param name="ownership">The ownership store.</param>
    /// <param name="history">The history.</param>
    /// <param name="id">The run.</param>
    /// <param name="owner">Who takes it.</param>
    /// <param name="options">The pauses between attempts.</param>
    /// <param name="stopping">The caller stops.</param>
    /// <returns>The run, or that it isn't the caller's.</returns>
    public static async Task<TakenRun> TakeAsync(
        IRunWaitStore waits,
        IExecutionOwnershipStore ownership,
        IExecutionHistoryRepository history,
        Guid id,
        string owner,
        ExecutionPlacementOptions options,
        CancellationToken stopping)
    {
        try
        {
            if (!await waits.TryWakeAsync(id, owner).ConfigureAwait(false))
            {
                return new TakenRun(false, null, null, null);
            }

            var row = await ownership.GetAsync(id).ConfigureAwait(false);
            var record = await history.GetExecutionAsync(id).ConfigureAwait(false);
            return new TakenRun(true, row, record, null);
        }
        catch (Exception ex)
        {
            for (var attempt = 0; !await PutBackAsync(waits, id, owner).ConfigureAwait(false); attempt++)
            {
                // Nobody else will, so not only until the caller stops.
                if (stopping.IsCancellationRequested && attempt >= 5)
                {
                    break;
                }

                await Task.Delay(options.Backoff(attempt), CancellationToken.None).ConfigureAwait(false);
            }

            return new TakenRun(false, null, null, ex);
        }
    }

    /// <summary>Parks a run again, as if it had never been taken.</summary>
    /// <param name="waits">The store of waits.</param>
    /// <param name="id">The run.</param>
    /// <param name="owner">Who took it.</param>
    /// <returns><c>false</c> when the store is down.</returns>
    public static async Task<bool> PutBackAsync(IRunWaitStore waits, Guid id, string owner)
    {
        try
        {
            await waits.TryReturnAsync(id, owner).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Ends a run as cancelled if it is parked. Tried until the store answers or the caller stops.</summary>
    /// <param name="history">The history.</param>
    /// <param name="id">The run.</param>
    /// <param name="reason">Why, or by whom.</param>
    /// <param name="options">The pauses between attempts.</param>
    /// <param name="stopping">The caller stops.</param>
    /// <returns>What to tell live viewers; <c>null</c> when it isn't parked.</returns>
    public static async Task<ParkedRunCancelled?> CancelAsync(
        IExecutionHistoryRepository history, Guid id, string reason, ExecutionPlacementOptions options, CancellationToken stopping)
    {
        for (var attempt = 0; ; attempt++)
        {
            var now = DateTimeOffset.UtcNow;
            try
            {
                return await history.EndExecutionAsync(id, ExecutionState.Cancelled, now, reason, onlyFrom: ExecutionState.Waiting, ct: stopping).ConfigureAwait(false)
                    == EndExecutionResult.Ended
                    ? new ParkedRunCancelled(id, reason, now)
                    : null;
            }
            catch (Exception)
            {
                try
                {
                    await Task.Delay(options.Backoff(attempt), stopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
            }
        }
    }
}
