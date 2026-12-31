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
            // Taken after a wait, and the node stopped before it had begun anything: nothing can happen twice.
            return row.JustTaken
                ? DecideWake(executionId, row, history, protector, codec)
                : Fail(", and this workflow is not set to resume after a node failure");
        }

        return Read(executionId, row, protector, codec, Fail) switch
        {
            RecoveryPlan.Resume { Checkpoint: var checkpoint } when released => new RecoveryPlan.Resume(checkpoint with { ResumesWithoutProgress = 0 }),
            RecoveryPlan.Resume { Checkpoint.ResumesWithoutProgress: >= MaxResumesWithoutProgress and var times }
                => Fail($", and it was resumed {times} times in a row without completing a node, so it is not resumed again"),
            var plan => plan,
        };
    }

    /// <summary>
    /// Decides what to do with a parked run that was just taken. No step was in flight, so it goes on whether or not the
    /// workflow resumes after a node failure, and that isn't counted as a resume.
    /// </summary>
    /// <param name="executionId">The execution.</param>
    /// <param name="row">The ownership row after it was taken, or <c>null</c>.</param>
    /// <param name="history">The history record, or <c>null</c> when there is none.</param>
    /// <param name="protector">Decrypts the checkpoint.</param>
    /// <param name="codec">Reads the checkpoint.</param>
    /// <returns>The plan.</returns>
    public static RecoveryPlan DecideWake(
        Guid executionId,
        ExecutionOwnership? row,
        ExecutionRecord? history,
        IExecutionCheckpointProtector protector,
        ExecutionCheckpointCodec codec)
    {
        if (row is null || history is { State: ExecutionState.Completed or ExecutionState.Failed or ExecutionState.Cancelled })
        {
            return new RecoveryPlan.RemoveRow();
        }

        var plan = Read(executionId, row, protector, codec, why => new RecoveryPlan.Fail($"The execution could not go on after its wait{why}."));
        return plan is RecoveryPlan.Resume resume ? new RecoveryPlan.Resume(resume.Checkpoint with { ResumesWithoutProgress = 0 }) : plan;
    }

    // The checkpoint as a plan to go on from it, or why that isn't possible.
    private static RecoveryPlan Read(
        Guid executionId, ExecutionOwnership row, IExecutionCheckpointProtector protector, ExecutionCheckpointCodec codec, Func<string, RecoveryPlan> fail)
    {
        if (row.Checkpoint is not { Length: > 0 } stored)
        {
            return fail(" before a checkpoint was saved, so it could not be resumed");
        }

        ExecutionCheckpoint checkpoint;
        try
        {
            checkpoint = codec.Deserialize(protector.Unprotect(stored));
        }
        catch (ExecutionCheckpointFormatException ex) when (ex.IsOtherVersion)
        {
            return AnotherVersion(ex.FoundVersion!.Value, fail);
        }
        catch (Exception ex)
        {
            return fail($", and its checkpoint could not be read ({ex.GetType().Name}), so it could not be resumed");
        }

        if (checkpoint.Version != ExecutionCheckpoint.CurrentVersion)
        {
            return AnotherVersion(checkpoint.Version, fail);
        }

        if (checkpoint.ExecutionId != executionId)
        {
            return fail(", and its checkpoint belongs to another execution, so it could not be resumed");
        }

        if (checkpoint.NotResumableReason is { Length: > 0 } why)
        {
            return fail($", and it could not be resumed: {why}");
        }

        return new RecoveryPlan.Resume(checkpoint);
    }

    private static RecoveryPlan AnotherVersion(int format, Func<string, RecoveryPlan> fail)
        => fail($", and its checkpoint was written by another version of DotFlow (format {format}), so it could not be resumed");

    private static RecoveryPlan Fail(string why) => new RecoveryPlan.Fail($"{ReasonPrefix}{why}.");
}
