// <copyright file="RecoveryPlannerTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using FluentAssertions;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Engine.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Xunit;

/// <summary>Phase 4.4 — what recovery does with an orphaned run.</summary>
public sealed class RecoveryPlannerTests
{
    private readonly Guid id = Guid.NewGuid();
    private readonly ReversingProtector protector = new();
    private readonly ExecutionCheckpointCodec codec = FakeCodec.Create();

    [Theory]
    [InlineData(ExecutionState.Completed)]
    [InlineData(ExecutionState.Failed)]
    [InlineData(ExecutionState.Cancelled)]
    public void TerminalHistory_OnlyRemovesTheRow_EvenForAResumableRun(ExecutionState state)
    {
        var plan = this.Decide(Row(resumable: true, checkpoint: this.Stored(Checkpoint())), History(state));

        plan.Should().BeOfType<RecoveryPlan.RemoveRow>();
    }

    [Fact]
    public void ANonResumableRun_IsFailedWithAClearReason()
    {
        var plan = this.Decide(Row(resumable: false), History(ExecutionState.Running));

        plan.Should().BeOfType<RecoveryPlan.Fail>().Which.Reason
            .Should().StartWith(RecoveryPlanner.ReasonPrefix).And.Contain("not set to resume");
    }

    [Fact]
    public void AResumableRunWithAUsableCheckpoint_IsResumed()
    {
        var checkpoint = Checkpoint();

        var plan = this.Decide(Row(resumable: true, checkpoint: this.Stored(checkpoint)), History(ExecutionState.Running));

        plan.Should().BeOfType<RecoveryPlan.Resume>().Which.Checkpoint.Should().BeSameAs(checkpoint);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(7, false)]
    public void ARunResumedThreeTimesWithoutProgress_IsFailedInsteadOfResumedAgain(int resumes, bool resumed)
    {
        var checkpoint = Checkpoint() with { ResumesWithoutProgress = resumes };

        var plan = this.Decide(Row(resumable: true, checkpoint: this.Stored(checkpoint)), History(ExecutionState.Running));

        if (resumed)
        {
            plan.Should().BeOfType<RecoveryPlan.Resume>();
        }
        else
        {
            plan.Should().BeOfType<RecoveryPlan.Fail>().Which.Reason
                .Should().StartWith(RecoveryPlanner.ReasonPrefix).And.Contain($"resumed {resumes} times in a row without completing a node");
        }
    }

    [Fact]
    public void AResumableRunWithNoRecordYet_IsResumedToo()
    {
        this.Decide(Row(resumable: true, checkpoint: this.Stored(Checkpoint())), null).Should().BeOfType<RecoveryPlan.Resume>();
    }

    [Fact]
    public void AMissingCheckpoint_FailsTheRun_NamingWhy()
    {
        this.Decide(Row(resumable: true, checkpoint: null), History(ExecutionState.Running))
            .Should().BeOfType<RecoveryPlan.Fail>().Which.Reason.Should().Contain("before a checkpoint was saved");
    }

    [Fact]
    public void AnUnreadableCheckpoint_FailsTheRun_WithoutLeakingItsContent()
    {
        this.Decide(Row(resumable: true, checkpoint: new byte[] { 1, 2, 3 }), History(ExecutionState.Running))
            .Should().BeOfType<RecoveryPlan.Fail>().Which.Reason.Should().Contain("could not be read").And.Contain("ArgumentException").And.NotContain("1, 2, 3");
    }

    [Fact]
    public void ACheckpointOfAnotherFormatVersion_FailsTheRun()
    {
        this.Decide(Row(resumable: true, checkpoint: this.Stored(Checkpoint() with { Version = 99 })), History(ExecutionState.Running))
            .Should().BeOfType<RecoveryPlan.Fail>().Which.Reason.Should().Contain("another version").And.Contain("99");
    }

    [Fact]
    public void ACheckpointOfAFormatFromTheFuture_FailsTheRun_AndNamesTheFormat()
    {
        // The real serializer refuses the bytes before there is a checkpoint to look at.
        var bytes = new byte[] { 0, 0, 0, 7, 1, 2, 3 };
        var plan = RecoveryPlanner.Decide(
            Guid.NewGuid(), Row(resumable: true, checkpoint: bytes), History(ExecutionState.Running), new AsItIs(), ExecutionCheckpointCodec.Default);

        plan.Should().BeOfType<RecoveryPlan.Fail>().Which.Reason.Should().Contain("another version").And.Contain("format 7");
    }

    private sealed class AsItIs : IExecutionCheckpointProtector
    {
        public byte[] Protect(byte[] plain) => plain;

        public byte[] Unprotect(byte[] protectedBytes) => protectedBytes;
    }

    [Fact]
    public void AParkedRun_GoesOn_WhateverTheWorkflowSaysAboutFailures_AndHoweverOftenItWasResumed()
    {
        var often = Checkpoint() with { ResumesWithoutProgress = RecoveryPlanner.MaxResumesWithoutProgress + 5 };

        RecoveryPlanner.DecideWake(this.id, Row(resumable: false, checkpoint: this.Stored(often)), History(ExecutionState.Running), this.protector, this.codec)
            .Should().BeOfType<RecoveryPlan.Resume>().Which.Checkpoint.ResumesWithoutProgress.Should().Be(0);
        RecoveryPlanner.DecideWake(this.id, Row(resumable: false, checkpoint: this.Stored(often)), History(ExecutionState.Cancelled), this.protector, this.codec)
            .Should().BeOfType<RecoveryPlan.RemoveRow>();
        RecoveryPlanner.DecideWake(this.id, Row(resumable: false, checkpoint: null), History(ExecutionState.Running), this.protector, this.codec)
            .Should().BeOfType<RecoveryPlan.Fail>().Which.Reason.Should().StartWith("The execution could not go on after its wait");
    }

    [Fact]
    public void ACheckpointMarkedNotResumable_FailsTheRun_WithItsReason()
    {
        this.Decide(Row(resumable: true, checkpoint: this.Stored(Checkpoint() with { NotResumableReason = "a loop was in flight" })), History(ExecutionState.Running))
            .Should().BeOfType<RecoveryPlan.Fail>().Which.Reason.Should().Contain("a loop was in flight");
    }

    [Fact]
    public void ACheckpointOfAnotherExecution_FailsTheRun()
    {
        this.Decide(Row(resumable: true, checkpoint: this.Stored(Checkpoint() with { ExecutionId = Guid.NewGuid() })), History(ExecutionState.Running))
            .Should().BeOfType<RecoveryPlan.Fail>();
    }

    [Fact]
    public void ARunHandedOverByAPlannedStop_IsResumed_AndItsResumeCountStartsAgain()
    {
        var row = Row(resumable: true, checkpoint: this.Stored(Checkpoint() with { ResumesWithoutProgress = RecoveryPlanner.MaxResumesWithoutProgress }));

        RecoveryPlanner.Decide(this.id, row, History(ExecutionState.Running), this.protector, this.codec, released: true)
            .Should().BeOfType<RecoveryPlan.Resume>().Which.Checkpoint.ResumesWithoutProgress.Should().Be(0);
        this.Decide(row, History(ExecutionState.Running)).Should().BeOfType<RecoveryPlan.Fail>(because: "a node that died may have been killed by the run");
    }

    [Fact]
    public void ARunThatWasJustTakenAfterAWait_GoesOn_ThoughItsWorkflowDoesNotResume()
    {
        var row = Row(resumable: false, checkpoint: this.Stored(Checkpoint() with { ResumesWithoutProgress = 9 })) with { JustTaken = true };

        this.Decide(row, History(ExecutionState.Running)).Should().BeOfType<RecoveryPlan.Resume>().Which.Checkpoint.ResumesWithoutProgress.Should().Be(0);
        this.Decide(row with { JustTaken = false }, History(ExecutionState.Running)).Should().BeOfType<RecoveryPlan.Fail>("a step may have begun");
        this.Decide(row, History(ExecutionState.Cancelled)).Should().BeOfType<RecoveryPlan.RemoveRow>();
    }

    private static ExecutionRecord History(ExecutionState state) => new(Guid.NewGuid(), Guid.NewGuid(), state, DateTimeOffset.UtcNow);

    private RecoveryPlan Decide(ExecutionOwnership? row, ExecutionRecord? history)
        => RecoveryPlanner.Decide(this.id, row, history, this.protector, this.codec);

    private ExecutionOwnership Row(bool resumable, byte[]? checkpoint = null) => new(this.id, Guid.NewGuid(), "me:1#1", resumable, checkpoint is null ? 0 : 1, checkpoint);

    private byte[] Stored(ExecutionCheckpoint checkpoint) => this.protector.Protect(this.codec.Serialize(checkpoint));

    private ExecutionCheckpoint Checkpoint() => new()
    {
        ExecutionId = this.id,
        Sequence = 1,
        Definition = ClusterHarness.Definition(resumable: true),
        Inputs = new Dictionary<string, object?>(),
        StartedAt = DateTimeOffset.UtcNow,
        Variables = new Dictionary<string, object?>(),
        CompletedNodes = Array.Empty<string>(),
        FailedNodes = Array.Empty<string>(),
        SkippedNodes = Array.Empty<string>(),
        NodeOutputs = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
        InactiveEdges = Array.Empty<int>(),
        ActivatedNodes = Array.Empty<string>(),
        RetryAttempts = new Dictionary<string, int>(),
        StartedNodes = Array.Empty<string>(),
    };
}
