// <copyright file="RecoveryPlanner.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

using Workflow.Core.Models;
using Workflow.Engine.Models;
using Workflow.Engine.Serialization;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>What to do with a run whose owner is gone.</summary>
public abstract record RecoveryPlan
{
    /// <summary>The run already finished (history is terminal): only the ownership row is left over.</summary>
    public sealed record RemoveRow : RecoveryPlan;

    /// <summary>Continue the run from its checkpoint.</summary>
    /// <param name="Checkpoint">The checkpoint.</param>
    public sealed record Resume(ExecutionCheckpoint Checkpoint) : RecoveryPlan;

    /// <summary>Mark the run Failed.</summary>
    /// <param name="Reason">The reason shown to the user.</param>
    public sealed record Fail(string Reason) : RecoveryPlan;
}

/// <summary>Phase 4.4 — decides what recovery does with an orphaned run. Pure.</summary>
public static class RecoveryPlanner
{
    /// <summary>The start of every failure reason.</summary>
    public const string ReasonPrefix = "The node running this execution stopped";

    /// <summary>A run whose checkpoint says it was resumed this many times in a row without completing a node is failed, not resumed.</summary>
    public const int MaxResumesWithoutProgress = 3;

    /// <summary>Decides.</summary>
    /// <param name="executionId">The execution.</param>
    /// <param name="row">The ownership row after the claim (with its checkpoint), or <c>null</c>.</param>
    /// <param name="history">The history record, or <c>null</c> when there is none.</param>
    /// <param name="protector">Decrypts the checkpoint.</param>
    /// <param name="codec">Reads the checkpoint.</param>
    /// <param name="released">
    /// Whether the previous owner handed the run over (a planned stop), so it can't be what killed the node: the
    /// count of resumes without progress starts again. Otherwise rolling restarts would fail a run with a long step.
    /// </param>
    /// <returns>The plan.</returns>
    public static RecoveryPlan Decide(
        Guid executionId,
        ExecutionOwnership? row,
        ExecutionRecord? history,
        IExecutionCheckpointProtector protector,
        ExecutionCheckpointCodec codec,
        bool released = false)
    {
        if (history is { State: ExecutionState.Completed or ExecutionState.Failed or ExecutionState.Cancelled })
        {
            return new RecoveryPlan.RemoveRow();
        }

        if (row is null)
        {
            return new RecoveryPlan.RemoveRow();
        }

        if (!row.Resumable)
        {
            return Fail(", and this workflow is not set to resume after a node failure");
        }

        if (row.Checkpoint is not { Length: > 0 } stored)
        {
            return Fail(" before a checkpoint was saved, so it could not be resumed");
        }

        ExecutionCheckpoint checkpoint;
        try
        {
            checkpoint = codec.Deserialize(protector.Unprotect(stored));
        }
        catch (ExecutionCheckpointFormatException ex) when (ex.IsOtherVersion)
        {
            return AnotherVersion(ex.FoundVersion!.Value);
        }
        catch (Exception ex)
        {
            return Fail($", and its checkpoint could not be read ({ex.GetType().Name}), so it could not be resumed");
        }

        if (checkpoint.Version != ExecutionCheckpoint.CurrentVersion)
        {
            return AnotherVersion(checkpoint.Version);
        }

        if (checkpoint.ExecutionId != executionId)
        {
            return Fail(", and its checkpoint belongs to another execution, so it could not be resumed");
        }

        if (checkpoint.NotResumableReason is { Length: > 0 } why)
        {
            return Fail($", and it could not be resumed: {why}");
        }

        if (released)
        {
            checkpoint = checkpoint with { ResumesWithoutProgress = 0 };
        }

        if (checkpoint.ResumesWithoutProgress >= MaxResumesWithoutProgress)
        {
            return Fail($", and it was resumed {checkpoint.ResumesWithoutProgress} times in a row without completing a node, so it is not resumed again");
        }

        return new RecoveryPlan.Resume(checkpoint);
    }

    private static RecoveryPlan AnotherVersion(int format)
        => Fail($", and its checkpoint was written by another version of DotFlow (format {format}), so it could not be resumed");

    private static RecoveryPlan Fail(string why) => new RecoveryPlan.Fail($"{ReasonPrefix}{why}.");
}
