// <copyright file="ExecutorCheckpointTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.TestKit;
using Akka.TestKit.Xunit2;
using FluentAssertions;
using LanguageExt;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Workflow.Core.Abstractions;
using Workflow.Core.Models;
using Workflow.Engine.Actors;
using Workflow.Engine.Messages;
using Workflow.Engine.Models;
using Workflow.Engine.Services;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Binding;
using Workflow.Modules.Builtin.Flow;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Tests.Findings;
using Xunit;

/// <summary>
/// Checkpointing and resume of <see cref="WorkflowExecutor"/> (plan 10, "Checkpoint and resume"):
/// with a sink, no node starts until a checkpoint that lists it is saved; a run continues from any of
/// its checkpoints without repeating what was recorded complete; constructs in flight make a
/// checkpoint non-resumable.
/// </summary>
public sealed class ExecutorCheckpointTests : TestKit
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    // ── The gate ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ANodeDoesNotStartUntilItsCheckpointIsSaved()
    {
        var g = Linear(out var a, out var b, out var c);
        var sink = new RecordingSink { BlockWhen = cp => cp.StartedNodes.Contains("b") };
        var (_, probe) = Launch(g.Build(), g.Services(), Guid.NewGuid(), sink);

        AwaitAssert(() => sink.Arrived.Should().Be(1), Timeout);
        a.Calls.Should().Be(1, because: "its own checkpoint was saved");
        ExpectNoTerminal(probe);
        b.Calls.Should().Be(0, because: "the checkpoint that lists it is still being saved");

        sink.Release();

        probe.FishForMessage(m => m is WorkflowCompleted, Timeout);
        (b.Calls, c.Calls).Should().Be((1, 1));
        var gating = sink.Saved.Single(cp => cp.StartedNodes.Contains("b"));
        gating.CompletedNodes.Should().Contain("a", because: "everything leading to b is in the checkpoint that clears it");
        sink.Saved.Select(cp => cp.Sequence).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
    }

    [Fact]
    public void OnlyOneSaveIsInFlight_AndNodesAskedForTogetherShareOneCheckpoint()
    {
        var g = new Builder();
        g.Step("a");
        g.Step("b");
        g.Step("c");
        g.Step("d");
        g.Edge("a", "output", "b").Edge("a", "output", "c").Edge("b", "output", "d").Edge("c", "output", "d");
        var sink = new RecordingSink();

        var result = RunToEnd(g.Build(), g.Services(), Guid.NewGuid(), sink);

        result.Should().BeOfType<WorkflowCompleted>();
        sink.MaxConcurrent.Should().Be(1);
        sink.Saved.Count(cp => cp.StartedNodes.Contains("b") && cp.StartedNodes.Contains("c")).Should().Be(1);
    }

    [Fact]
    public void WhenTheSinkSaysOwnershipIsLost_NothingMoreStarts_AndNothingIsWritten()
    {
        var history = new CountingHistory();
        var states = new CountingStateStore();
        var g = Linear(out var a, out var b, out var c);
        g.Configure = s => s.AddSingleton<IExecutionHistoryRepository>(history).AddSingleton<IExecutionStateStore>(states);
        var sink = new RecordingSink { RefuseWhen = cp => cp.StartedNodes.Contains("b") };
        var id = Guid.NewGuid();
        var terminals = CreateTestProbe();
        Sys.EventStream.Subscribe(terminals, typeof(WorkflowFailed));
        Sys.EventStream.Subscribe(terminals, typeof(WorkflowCompleted));

        var (executor, probe) = Launch(g.Build(), g.Services(), id, sink);
        probe.Watch(executor);
        var seen = new List<object>();
        probe.FishForMessage(m =>
        {
            seen.Add(m);
            return m is Terminated;
        }, Timeout);

        (a.Calls, b.Calls, c.Calls).Should().Be((1, 0, 0));
        seen.Should().NotContain(m => m is WorkflowCompleted || m is WorkflowFailed, because: "no terminal event is published");
        seen.OfType<ExecutionStateChanged>().Should().OnlyContain(m => m.NewState == ExecutionState.Running);
        terminals.ExpectNoMsg(TimeSpan.FromMilliseconds(200));
        history.StatusUpdates.Should().BeEmpty(because: "the new owner writes the status");
        states.Saves.Should().Be(0, because: "the new owner writes the snapshots");
    }

    [Fact]
    public void WhenTheSinkKeepsThrowing_TheRunFailsWithAClearReason_AndTheWaitingNodeNeverStarts()
    {
        var g = Linear(out _, out var b, out _);
        var sink = new RecordingSink { ThrowWhen = cp => cp.StartedNodes.Contains("b") };

        var result = RunToEnd(g.Build(), g.Services(), Guid.NewGuid(), sink);

        var failed = result.Should().BeOfType<WorkflowFailed>().Subject;
        failed.Error.Message.Should().Contain("checkpoint").And.Contain("could not be saved");
        sink.Threw.Should().BeGreaterThan(1, because: "a throwing sink is retried a few times first");
        b.Calls.Should().Be(0);
    }

    [Fact]
    public void ASinkThatThrowsOnceIsRetried_AndTheRunGoesOn()
    {
        var g = Linear(out _, out _, out var c);
        var throwsLeft = 1;
        var sink = new RecordingSink { ThrowWhen = cp => cp.StartedNodes.Contains("b") && Interlocked.Decrement(ref throwsLeft) >= 0 };

        var result = RunToEnd(g.Build(), g.Services(), Guid.NewGuid(), sink);

        result.Should().BeOfType<WorkflowCompleted>();
        c.Calls.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancellingWhileASaveIsBlocked_StartsNothing_EvenWhenTheSaveLaterSucceeds(bool sinkIgnoresCancellation)
    {
        var g = Linear(out _, out var b, out _);

        // Keep the executor alive after the cancel, so the late acknowledgement reaches it~
        g.Configure = s => s.AddSingleton(new ExecutorLifecycleOptions { TerminalGracePeriod = TimeSpan.FromSeconds(30) });
        var sink = new RecordingSink { BlockWhen = cp => cp.StartedNodes.Contains("b"), IgnoreCancellation = sinkIgnoresCancellation };
        var id = Guid.NewGuid();
        var (executor, probe) = Launch(g.Build(), g.Services(), id, sink);
        AwaitAssert(() => sink.Arrived.Should().Be(1), Timeout);

        executor.Tell(new CancelExecution(id));
        var terminal = probe.FishForMessage(m => m is WorkflowFailed, Timeout);
        sink.Release();
        if (sinkIgnoresCancellation)
        {
            AwaitAssert(() => sink.Saved.Should().Contain(cp => cp.StartedNodes.Contains("b")), Timeout);
        }

        var after = probe.ReceiveWhile(TimeSpan.FromMilliseconds(300), m => m);
        ((WorkflowFailed)terminal).Cancelled.Should().BeTrue();
        after.Should().NotContain(m => m is WorkflowFailed || m is WorkflowCompleted, because: "the run is over");
        after.OfType<NodeStateChanged>().Should().NotContain(m => m.NodeId == "b");
        b.Calls.Should().Be(0);
        Sys.Stop(executor);
    }

    [Fact]
    public void PausingWhileASaveIsBlocked_KeepsTheNodeUnstarted_AndResumingStartsIt()
    {
        var g = Linear(out _, out var b, out var c);
        var sink = new RecordingSink { BlockWhen = cp => cp.StartedNodes.Contains("b") };
        var id = Guid.NewGuid();
        var (executor, probe) = Launch(g.Build(), g.Services(), id, sink);
        AwaitAssert(() => sink.Arrived.Should().Be(1), Timeout);

        executor.Tell(new PauseExecution(id));
        probe.FishForMessage(m => m is ExecutionPaused, Timeout);
        sink.Release();
        AwaitAssert(() => sink.Saved.Should().Contain(cp => cp.StartedNodes.Contains("b")), Timeout);
        ExpectNoTerminal(probe);
        b.Calls.Should().Be(0, because: "the run is paused");

        executor.Tell(new ResumeExecution(id));

        probe.FishForMessage(m => m is WorkflowCompleted, Timeout);
        (b.Calls, c.Calls).Should().Be((1, 1), because: "the waiting node wasn't lost");
    }

    [Fact]
    public void WithoutASink_ThereIsNoCheckpointWork()
    {
        var g = Linear(out _, out _, out _);
        var plain = ActorOfAsTestActorRef<WorkflowExecutor>(
            WorkflowExecutor.Props(Guid.NewGuid(), g.Build(), new Dictionary<string, object?>(), g.Services()));
        var withSink = ActorOfAsTestActorRef<WorkflowExecutor>(
            WorkflowExecutor.Props(Guid.NewGuid(), g.Build(), new Dictionary<string, object?>(), g.Services(), null, new RecordingSink()));

        GateOf(plain.UnderlyingActor).Should().BeNull();
        GateOf(withSink.UnderlyingActor).Should().NotBeNull();

        var result = RunToEnd(g.Build(), g.Services(), Guid.NewGuid(), null);
        result.Should().BeOfType<WorkflowCompleted>();
    }

    private static void ExpectNoTerminal(TestProbe probe)
        => probe.ReceiveWhile(TimeSpan.FromMilliseconds(300), m => m)
            .Should().NotContain(m => m is WorkflowCompleted || m is WorkflowFailed);

    private static object? GateOf(WorkflowExecutor executor)
        => typeof(WorkflowExecutor).GetField("_gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(executor);

    // ── Resume from every checkpoint ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("linear")]
    [InlineData("diamond")]
    public void ResumingFromEveryCheckpointOfARun_GivesTheSameResult_WithoutRepeatingCompletedNodes(string shape)
    {
        var g = shape == "linear" ? Linear(out _, out _, out _) : Diamond();
        var definition = g.Build();
        var services = g.Services();
        var id = Guid.NewGuid();
        var sink = new RecordingSink();

        var full = RunToEnd(definition, services, id, sink);
        full.Should().BeOfType<WorkflowCompleted>(because: "{0}", (full as WorkflowFailed)?.Error.Message);
        var expectedOutputs = Normalize(((WorkflowCompleted)full).Outputs);
        var expectedVariables = g.Seen();
        var expectedRan = g.Log.Snapshot().ToHashSet();
        var checkpoints = sink.Saved.ToList();
        checkpoints.Should().HaveCountGreaterThan(2);
        checkpoints.Should().OnlyContain(cp => cp.NotResumableReason == null);

        foreach (var cp in checkpoints)
        {
            g.Log.Clear();
            g.ResetSeen();
            var resumedSink = new RecordingSink();

            var resumed = RunToEnd(definition, services, id, resumedSink, cp);

            var because = $"resumed from checkpoint {cp.Sequence} (started: {string.Join(",", cp.StartedNodes)})";
            resumed.Should().BeOfType<WorkflowCompleted>(because + ": {0}", (resumed as WorkflowFailed)?.Error.Message);
            Normalize(((WorkflowCompleted)resumed).Outputs).Should().BeEquivalentTo(expectedOutputs, because);
            var ran = g.Log.Snapshot();

            // what each node saw (its variables for end, its input ports for j) is the same wherever it runs~
            g.Seen().Should().BeEquivalentTo(
                expectedVariables.Where(kv => ran.Contains(kv.Key.StartsWith("var:", StringComparison.Ordinal) ? "end" : kv.Key["inputs:".Length..])),
                because);
            ran.Should().NotIntersectWith(cp.CompletedNodes, because + ": nothing recorded complete runs again");
            ran.Should().OnlyHaveUniqueItems(because);
            ran.ToHashSet().Should().BeEquivalentTo(expectedRan.Except(cp.CompletedNodes).ToHashSet(), because);
            ran.Should().Contain(cp.StartedNodes.Where(n => !cp.CompletedNodes.Contains(n) && !cp.SkippedNodes.Contains(n)), because);
            if (resumedSink.Saved.Count > 0)
            {
                resumedSink.Saved[0].Sequence.Should().Be(cp.Sequence + 1, because + ": the sequence continues");
            }
        }
    }

    [Fact]
    public void ANodeThatFinishesWithNothingToStart_IsRecordedWhileOthersStillRun()
    {
        var g = new Builder();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var quick = g.Step("quick");
        var slow = g.Step("slow", run: async (_, _, ct) =>
        {
            await release.Task.WaitAsync(ct).ConfigureAwait(false);
            return ModuleResult.Ok(new Dictionary<string, object?> { ["output"] = "slow-done" });
        });
        g.Step("join");
        g.Edge("quick", "output", "join", "x").Edge("slow", "output", "join", "y");
        var (definition, services, id) = (g.Build(), g.Services(), Guid.NewGuid());
        var sink = new RecordingSink();

        // The node "dies" while slow runs: quick finished, but the join can't start yet~
        var (executor, probe) = Launch(definition, services, id, sink);
        AwaitAssert(() => sink.Saved.Should().Contain(cp => cp.CompletedNodes.Contains("quick")), Timeout);
        slow.Calls.Should().Be(1);
        probe.Watch(executor);
        Sys.Stop(executor);
        probe.FishForMessage(m => m is Terminated, Timeout);
        release.TrySetResult();

        RunToEnd(definition, services, id, new RecordingSink(), sink.Saved[^1]).Should().BeOfType<WorkflowCompleted>();

        quick.Calls.Should().Be(1, because: "it had completed before the crash");
        slow.Calls.Should().Be(2, because: "it was in flight");
    }

    [Fact]
    public void ACheckpointWithNothingLeftToRun_CompletesTheRun()
    {
        var g = Linear(out _, out _, out _);
        var id = Guid.NewGuid();
        var sink = new RecordingSink();
        RunToEnd(g.Build(), g.Services(), id, sink).Should().BeOfType<WorkflowCompleted>();
        var done = sink.Saved.Last() with
        {
            CompletedNodes = new[] { "a", "b", "c", "end" },
            StartedNodes = Array.Empty<string>(),
            SkippedNodes = Array.Empty<string>(),
        };
        g.Log.Clear();

        RunToEnd(g.Build(), g.Services(), id, new RecordingSink(), done).Should().BeOfType<WorkflowCompleted>();

        g.Log.Snapshot().Should().BeEmpty();
    }

    [Fact]
    public void AResumedRun_AddsToTheHistoryOfTheOriginal_WithoutASecondRecord()
    {
        var g = Linear(out _, out _, out _);
        var id = Guid.NewGuid();
        var sink = new RecordingSink();
        RunToEnd(g.Build(), g.Services(), id, sink).Should().BeOfType<WorkflowCompleted>();
        var cp = sink.Saved.First(c => c.StartedNodes.Contains("b"));
        var history = new CountingHistory();
        g.Configure = s => s.AddSingleton<IExecutionHistoryRepository>(history);
        g.Log.Clear();

        RunToEnd(g.Build(), g.Services(), id, new RecordingSink(), cp).Should().BeOfType<WorkflowCompleted>();

        history.Created.Should().Be(0, because: "the record already exists");
        history.StatusUpdates.Should().NotBeEmpty().And.OnlyContain(s => s == ExecutionState.Completed);
        history.NodeRows.Should().BeEquivalentTo(new[] { "b", "c", "end" }, because: "a repeated node adds a row; nothing is upserted");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARunThatAnotherNodeTookOver_WritesNeitherItsStatusNorItsVariables(bool stillOwned)
    {
        var g = new Builder();
        g.Step("a", writes: ("v", "from a"));
        var history = new CountingHistory();
        var variables = new Moq.Mock<IVariableStore>();
        variables.Setup(v => v.GetAllVariablesAsync(Moq.It.IsAny<VariableScope>(), Moq.It.IsAny<CancellationToken>()))
            .Returns(Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>()));
        g.Configure = s =>
        {
            s.AddSingleton<IExecutionHistoryRepository>(history);
            s.AddSingleton(variables.Object);
        };
        var id = Guid.NewGuid();
        var probe = CreateTestProbe();
        var executor = probe.ChildActorOf(WorkflowExecutor.Props(
            id, g.Build(), new Dictionary<string, object?>(), g.Services(), stillOwned: () => Task.FromResult(stillOwned)));
        probe.Watch(executor);
        executor.Tell(new StartExecution(id));

        probe.FishForMessage(m => m is WorkflowCompleted, Timeout);
        probe.ExpectMsg<Workflow.Engine.Cluster.ExecutionEndRecorded>(Timeout);
        probe.ExpectTerminated(executor, Timeout);

        history.StatusUpdates.Contains(ExecutionState.Completed).Should().Be(stillOwned);
        variables.Verify(
            v => v.SetVariableAsync(Moq.It.IsAny<VariableScope>(), "v", Moq.It.IsAny<object?>(), Moq.It.IsAny<CancellationToken>()),
            stillOwned ? Moq.Times.AtLeastOnce() : Moq.Times.Never());
    }

    [Fact]
    public void AFreshRun_NeverCountsResumes()
    {
        var g = Linear(out _, out _, out _);
        var sink = new RecordingSink();

        RunToEnd(g.Build(), g.Services(), Guid.NewGuid(), sink).Should().BeOfType<WorkflowCompleted>();

        sink.Saved.Should().NotBeEmpty().And.OnlyContain(c => c.ResumesWithoutProgress == 0);
    }

    [Fact]
    public void AResumedRun_CountsFromItsFirstCheckpoint_BeforeAnyNodeStarts_AndResetsOnceANodeCompletes()
    {
        var g = Linear(out _, out _, out _);
        var id = Guid.NewGuid();
        var first = new RecordingSink();
        RunToEnd(g.Build(), g.Services(), id, first).Should().BeOfType<WorkflowCompleted>();
        var cp = first.Saved.First(c => c.StartedNodes.Contains("b")) with { ResumesWithoutProgress = 1 };
        g.Log.Clear();

        // Hold the first checkpoint of the resumed run: it must be saved before node b is started.
        var resumed = new RecordingSink { BlockWhen = c => c.Sequence == cp.Sequence + 1 };
        var (executor, probe) = Launch(g.Build(), g.Services(), id, resumed, cp);
        AwaitAssert(() => resumed.Arrived.Should().Be(1), Timeout);
        g.Log.Snapshot().Should().BeEmpty(because: "the resume is counted before the node that may kill the process starts");
        resumed.Release();
        probe.FishForMessage(m => m is WorkflowCompleted, Timeout);
        probe.Watch(executor);
        probe.ExpectTerminated(executor, Timeout);

        resumed.Saved[0].ResumesWithoutProgress.Should().Be(2, because: "one more resume with no node completed since");
        resumed.Saved[^1].CompletedNodes.Count.Should().BeGreaterThan(cp.CompletedNodes.Count);
        resumed.Saved[^1].ResumesWithoutProgress.Should().Be(0, because: "progress was made");
    }

    [Fact]
    public void ACrashInARetryDelay_KeepsTheAttemptCount()
    {
        var g = new Builder();
        var x = g.Step(
            "x",
            run: (_, _, _) => Task.FromResult(ModuleResult.Fail("boom", new InvalidOperationException("boom"))),
            errorHandling: new ErrorHandling(ErrorBehavior.Retry),
            retry: new RetryPolicy(MaxAttempts: 3, DelayMs: 20, BackoffMultiplier: 1, MaxDelayMs: 20));
        var id = Guid.NewGuid();
        var sink = new RecordingSink();

        RunToEnd(g.Build(), g.Services(), id, sink).Should().BeOfType<WorkflowFailed>();
        x.Calls.Should().Be(3);
        var inDelay = sink.Saved.First(cp => cp.RetryAttempts.GetValueOrDefault("x") == 2 && cp.StartedNodes.Contains("x"));
        inDelay.FailedNodes.Should().NotContain("x", because: "it is to run again, not failed");
        x.Reset();

        var resumed = RunToEnd(g.Build(), g.Services(), id, new RecordingSink(), inDelay);

        resumed.Should().BeOfType<WorkflowFailed>();
        x.Calls.Should().Be(1, because: "two attempts were already used when the delay began");
    }

    // ── Constructs ───────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("loop")]
    [InlineData("parallel")]
    [InlineData("trycatch")]
    [InlineData("transaction")]
    [InlineData("region")]
    [InlineData("errorhandler")]
    public void AConstructInFlight_IsNotResumable_AndAfterItSettlesResumeDoesNotRepeatIt(string kind)
    {
        var g = Construct(kind, out var hold, out var inside);
        var definition = g.Build();
        var services = g.Services();
        var id = Guid.NewGuid();
        var sink = new RecordingSink();
        var (executor, probe) = Launch(definition, services, id, sink);

        if (hold is not null)
        {
            AwaitAssert(() => g.Log.Snapshot().Should().Contain("inside"), Timeout);
            var inFlight = sink.Saved.Last();
            inFlight.NotResumableReason.Should().NotBeNullOrWhiteSpace(because: "the body is running");
            RunToEnd(definition, services, id, new RecordingSink(), inFlight)
                .Should().BeOfType<WorkflowFailed>().Which.Error.Message.Should().Contain("could not be resumed after a node failure");
            hold.SetResult();
        }

        probe.FishForMessage(m => m is WorkflowCompleted, Timeout);
        probe.Watch(executor);
        probe.ExpectTerminated(executor, Timeout);

        var marked = sink.Saved.Where(cp => cp.NotResumableReason != null).ToList();
        marked.Should().NotBeEmpty(because: "a checkpoint gates the start of the construct");
        foreach (var cp in marked)
        {
            var failed = RunToEnd(definition, services, id, new RecordingSink(), cp);
            failed.Should().BeOfType<WorkflowFailed>().Which.Error.Message.Should().Contain("could not be resumed after a node failure");
        }

        var settled = sink.Saved.First(cp => cp.StartedNodes.Contains("after"));
        settled.NotResumableReason.Should().BeNull(because: "the construct has settled; the successor's checkpoint says so");
        var insideBefore = inside();
        g.Log.Clear();

        var resumed = RunToEnd(definition, services, id, new RecordingSink(), settled);

        resumed.Should().BeOfType<WorkflowCompleted>(because: "{0}", (resumed as WorkflowFailed)?.Error.Message);
        g.Log.Snapshot().Should().Equal("after");
        inside().Should().Be(insideBefore, because: "the construct isn't repeated");
    }

    // ── Bad checkpoints ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ACheckpointOfAnotherVersionOrExecution_FailsTheRunCleanly()
    {
        var g = Linear(out var a, out _, out _);
        var id = Guid.NewGuid();
        var sink = new RecordingSink();
        RunToEnd(g.Build(), g.Services(), id, sink).Should().BeOfType<WorkflowCompleted>();
        var good = sink.Saved.First();
        a.Reset();

        var wrongVersion = RunToEnd(g.Build(), g.Services(), id, new RecordingSink(), good with { Version = 99 });
        var wrongExecution = RunToEnd(g.Build(), g.Services(), id, new RecordingSink(), good with { ExecutionId = Guid.NewGuid() });

        foreach (var result in new[] { wrongVersion, wrongExecution })
        {
            result.Should().BeOfType<WorkflowFailed>().Which.Error.Message
                .Should().Contain("could not be resumed after a node failure");
        }

        a.Calls.Should().Be(0, because: "nothing runs from a checkpoint that isn't ours");
    }

    // ── Fixtures ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>a → b (writes one) → c (writes two) → end (records the variables it sees).</summary>
    private static Builder Linear(out StepModule a, out StepModule b, out StepModule c)
    {
        var g = new Builder();
        a = g.Step("a");
        b = g.Step("b", writes: ("one", "1"));
        c = g.Step("c", writes: ("two", "2"));
        g.Step("end", run: g.RecordVariables);
        g.Edge("a", "output", "b").Edge("b", "output", "c").Edge("c", "output", "end");
        return g;
    }

    /// <summary>
    /// src → (value.status == 200) b / (value.status != 200) c → d → set → router (yes / no) → end:
    /// a conditional diamond, a join after a skipped branch, a variable write and port routing.
    /// </summary>
    private static Builder Diamond()
    {
        var g = new Builder();
        g.Add(
            new StepModule("cpt.src", g.Log, outputs: new[] { "res" }, run: (_, _, _) => Task.FromResult(
                ModuleResult.Ok(new Dictionary<string, object?> { ["res"] = new Dictionary<string, object?> { ["status"] = 200 } }))),
            "src");
        g.Step("b");
        g.Step("c");
        g.Step("d");
        g.Step("set", writes: ("seen", "yes"));
        g.Add(
            new StepModule("cpt.router", g.Log, outputs: new[] { "yes", "no" }, run: (_, _, _) => Task.FromResult(
                ModuleResult.WithActivePorts(new Dictionary<string, object?> { ["yes"] = true }, new[] { "yes" }))),
            "router");
        g.Step("yes");
        g.Step("no");
        g.Step("end", run: g.RecordVariables);

        // j gets a value from b only: the edge from src is false, and must stay false after a resume~
        g.Step("j", run: g.RecordInputs("j"));
        g.Edge("src", "res", "j", "x", "value.status != 200").Edge("b", "output", "j", "y");

        // p1 completes and fires j2, then p2 (held until q ran) completes with a false edge into j2:
        // j2 still runs, because p1 had fired into it~
        var qRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        g.Step("p1");
        g.Step("q", run: (_, _, _) =>
        {
            qRan.TrySetResult();
            return Task.FromResult(ModuleResult.Ok(new Dictionary<string, object?> { ["output"] = "q-done" }));
        });
        g.Add(
            new StepModule("cpt.p2", g.Log, outputs: new[] { "res" }, run: async (_, _, ct) =>
            {
                await qRan.Task.WaitAsync(ct).ConfigureAwait(false);
                return ModuleResult.Ok(new Dictionary<string, object?> { ["res"] = new Dictionary<string, object?> { ["status"] = 200 } });
            }),
            "p2");
        g.Step("j2");
        g.Edge("p1", "output", "q").Edge("p1", "output", "j2").Edge("p2", "res", "j2", cond: "value.status != 200");

        g.Edge("src", "res", "b", cond: "value.status == 200")
            .Edge("src", "res", "c", cond: "value.status != 200")
            .Edge("b", "output", "d")
            .Edge("c", "output", "d")
            .Edge("d", "output", "set")
            .Edge("set", "output", "router")
            .Edge("router", "yes", "yes")
            .Edge("router", "no", "no")
            .Edge("yes", "output", "end")
            .Edge("no", "output", "end");
        return g;
    }

    /// <summary>
    /// A graph with the construct <paramref name="kind"/> between "before" and "after"; "inside" is a
    /// node its body runs (held until <paramref name="hold"/> is set, when there is one).
    /// </summary>
    private static Builder Construct(string kind, out TaskCompletionSource? hold, out Func<int> inside)
    {
        var g = new Builder();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hold = kind is "region" or "errorhandler" ? null : release;
        Func<ModuleExecutionContext, int, CancellationToken, Task<ModuleResult>> body = async (ctx, _, ct) =>
        {
            await release.Task.WaitAsync(ct).ConfigureAwait(false);
            return ModuleResult.Ok(new Dictionary<string, object?> { ["output"] = "body" });
        };
        StepModule? inner = null;
        CollectingTerminalModule? terminal = null;
        inside = () => inner?.Calls ?? terminal!.StreamCalls;

        g.Step("before");
        switch (kind)
        {
            case "loop":
                g.Add(new ForEachModule(), "loop", ("collection", new object[] { 1, 2 }));
                inner = g.Step("inside", run: body);
                g.Edge("before", "output", "loop").Edge("loop", "loopBody", "inside").Edge("loop", "done", "after");
                break;
            case "parallel":
                g.Add(new ParallelModule(), "par", ("branches", new[] { "b0", "b1" }));
                inner = g.Step("inside", run: body);
                g.Step("other");
                g.Edge("before", "output", "par").Edge("par", "b0", "inside").Edge("par", "b1", "other").Edge("par", "done", "after");
                break;
            case "trycatch":
                g.Add(new TryCatchModule(), "tc");
                inner = g.Step("inside", run: body);
                g.Edge("before", "output", "tc").Edge("tc", "try", "inside").Edge("tc", "done", "after");
                break;
            case "transaction":
                g.Add(
                    new StepModule(
                        "cpt.txn",
                        g.Log,
                        outputs: new[] { "output", "transactionBody", "committed", "rolledBack" },
                        run: (_, _, _) => Task.FromResult(ModuleResult.WithTransaction(new Dictionary<string, object?>(), new TransactionRequest()))),
                    "txn");
                inner = g.Step("inside", run: body);
                g.Edge("before", "output", "txn").Edge("txn", "transactionBody", "inside").Edge("txn", "committed", "after");
                break;
            case "region":
                g.Add(new StreamSourceModule("cpt.stream", new[] { "x", "y" }), "src");
                terminal = new CollectingTerminalModule("cpt.collect");
                g.Add(terminal, "collect");
                g.Edge("before", "output", "src").Edge("src", "items", "collect", "items").Edge("collect", "count", "after");
                break;
            case "errorhandler":
                // inside fails and runs its handler; side waits for the handler, then lets "after" run
                var handlerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                inner = g.Step(
                    "inside",
                    run: (_, _, _) => Task.FromResult(ModuleResult.Fail("boom", new InvalidOperationException("boom"))),
                    errorHandling: new ErrorHandling(ErrorBehavior.UseErrorHandler, "handler"));
                g.Step("handler", run: (_, _, _) =>
                {
                    handlerDone.TrySetResult();
                    return Task.FromResult(ModuleResult.Ok(new Dictionary<string, object?> { ["output"] = "handled" }));
                });
                g.Step("side", run: async (_, _, ct) =>
                {
                    await handlerDone.Task.WaitAsync(ct).ConfigureAwait(false);
                    await Task.Delay(300, ct).ConfigureAwait(false); // the handler path reports back meanwhile
                    return ModuleResult.Ok(new Dictionary<string, object?> { ["output"] = "side" });
                });
                g.Edge("before", "output", "inside").Edge("before", "output", "side").Edge("side", "output", "after");
                break;
        }

        g.Step("after");
        return g;
    }

    private static Dictionary<string, string?> Normalize(HashMap<string, object?> outputs)
        => new(outputs.Select(kv => new KeyValuePair<string, string?>(kv.Key, kv.Value?.ToString())));

    private (IActorRef Executor, TestProbe Probe) Launch(
        WorkflowDefinition definition,
        IServiceProvider services,
        Guid id,
        IExecutionCheckpointSink? sink,
        ExecutionCheckpoint? resumeFrom = null)
    {
        var probe = CreateTestProbe();
        var executor = probe.ChildActorOf(
            WorkflowExecutor.Props(id, definition, new Dictionary<string, object?>(), services, null, sink, resumeFrom));
        executor.Tell(new StartExecution(id));
        return (executor, probe);
    }

    /// <summary>Runs to the terminal message and waits for the executor to stop (so ids can be reused).</summary>
    private object RunToEnd(
        WorkflowDefinition definition,
        IServiceProvider services,
        Guid id,
        IExecutionCheckpointSink? sink,
        ExecutionCheckpoint? resumeFrom = null)
    {
        var (executor, probe) = Launch(definition, services, id, sink, resumeFrom);
        var terminal = probe.FishForMessage(m => m is WorkflowCompleted or WorkflowFailed, Timeout);
        probe.Watch(executor);
        probe.ExpectTerminated(executor, Timeout);
        return terminal;
    }

    // ── Stubs ────────────────────────────────────────────────────────────────────────────────────

    private sealed class Builder
    {
        private readonly List<IWorkflowModule> modules = new();
        private readonly List<NodeDefinition> nodes = new();
        private readonly List<ConnectionDefinition> edges = new();
        private readonly Dictionary<string, string?> seen = new();
        private WorkflowDefinition? built;

        public ExecutionLog Log { get; } = new();

        public Action<IServiceCollection>? Configure { get; set; }

        public StepModule Step(
            string nodeId,
            string[]? outputs = null,
            Func<ModuleExecutionContext, int, CancellationToken, Task<ModuleResult>>? run = null,
            (string Name, string Value)? writes = null,
            ErrorHandling? errorHandling = null,
            RetryPolicy? retry = null)
        {
            if (writes is { } w)
            {
                run = (_, _, _) => Task.FromResult(ModuleResult.Ok(
                    new Dictionary<string, object?> { ["output"] = nodeId + "-done" },
                    new Dictionary<string, object?> { [w.Name] = w.Value }));
            }

            var module = new StepModule("cpt." + nodeId, this.Log, outputs: outputs, run: run);
            this.modules.Add(module);
            this.nodes.Add(FindingDefs.Node(nodeId, module.ModuleId, errorHandling: errorHandling, retry: retry));
            return module;
        }

        public void Add(IWorkflowModule module, string nodeId, params (string Key, object? Value)[] properties)
        {
            this.modules.Add(module);
            this.nodes.Add(FindingDefs.Node(nodeId, module.ModuleId, properties));
        }

        public Builder Edge(string from, string fromPort, string to, string toPort = "input", string? cond = null)
        {
            this.edges.Add(new ConnectionDefinition(from, fromPort, to, toPort, cond));
            return this;
        }

        public WorkflowDefinition Build() => this.built ??= FindingDefs.Definition(this.nodes, this.edges);

        public IServiceProvider Services() => FindingDefs.Services(this.modules, s =>
        {
            s.AddSingleton<IExpressionEvaluator>(new JintExpressionEvaluator(NullLogger<JintExpressionEvaluator>.Instance));
            s.AddSingleton<IPropertyBinder>(sp => new PropertyBinder(sp.GetService<IExpressionEvaluator>()));
            s.AddSingleton(new ExecutorLifecycleOptions { TerminalGracePeriod = TimeSpan.Zero });
            this.Configure?.Invoke(s);
        });

        public Task<ModuleResult> RecordVariables(ModuleExecutionContext context, int call, CancellationToken ct)
        {
            lock (this.seen)
            {
                foreach (var (name, value) in context.Variables)
                {
                    this.seen["var:" + name] = value?.ToString();
                }
            }

            return Task.FromResult(ModuleResult.Ok(new Dictionary<string, object?> { ["output"] = "end-done" }));
        }

        /// <summary>A module run that notes which input ports the node received a value on.</summary>
        public Func<ModuleExecutionContext, int, CancellationToken, Task<ModuleResult>> RecordInputs(string nodeId) => (context, _, _) =>
        {
            lock (this.seen)
            {
                this.seen["inputs:" + nodeId] = string.Join(",", context.Inputs.Keys.Where(k => !k.StartsWith("__", StringComparison.Ordinal)).OrderBy(k => k, StringComparer.Ordinal));
            }

            return Task.FromResult(ModuleResult.Ok(new Dictionary<string, object?> { ["output"] = nodeId + "-done" }));
        };

        public Dictionary<string, string?> Seen()
        {
            lock (this.seen)
            {
                return new(this.seen);
            }
        }

        public void ResetSeen()
        {
            lock (this.seen)
            {
                this.seen.Clear();
            }
        }
    }

    private sealed class ExecutionLog
    {
        private readonly ConcurrentQueue<string> ran = new();

        public void Add(string nodeId) => this.ran.Enqueue(nodeId);

        public List<string> Snapshot() => this.ran.ToList();

        public void Clear() => this.ran.Clear();
    }

    /// <summary>A module that logs the node it runs for and counts its calls.</summary>
    private sealed class StepModule : IWorkflowModule
    {
        private readonly ExecutionLog log;
        private readonly string[] outputs;
        private readonly Func<ModuleExecutionContext, int, CancellationToken, Task<ModuleResult>>? run;
        private int calls;

        public StepModule(
            string moduleId,
            ExecutionLog log,
            string[]? outputs = null,
            Func<ModuleExecutionContext, int, CancellationToken, Task<ModuleResult>>? run = null)
        {
            this.ModuleId = moduleId;
            this.log = log;
            this.outputs = outputs ?? new[] { "output" };
            this.run = run;
        }

        public int Calls => this.calls;

        public string ModuleId { get; }

        public string DisplayName => this.ModuleId;

        public string Category => "Test";

        public string Description => "checkpoint test step";

        public string Icon => "🧪";

        public Version Version => new(1, 0);

        public ModuleSchema Schema => new(
            new[] { PortDefinition.Create<object>("input", isRequired: false) }.ToArr(),
            this.outputs.Select(p => PortDefinition.Create<object>(p, isRequired: false)).ToArr(),
            Arr<ModulePropertyDefinition>.Empty);

        public void Reset() => Interlocked.Exchange(ref this.calls, 0);

        public Task<ModuleResult> ExecuteAsync(ModuleExecutionContext context, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref this.calls);
            this.log.Add(context.NodeId);
            return this.run is not null
                ? this.run(context, call, cancellationToken)
                : Task.FromResult(ModuleResult.Ok(this.outputs.ToDictionary(o => o, _ => (object?)(context.NodeId + "-done"))));
        }
    }

    private sealed class RecordingSink : IExecutionCheckpointSink
    {
        private readonly object sync = new();
        private readonly List<ExecutionCheckpoint> saved = new();
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrived;
        private int threw;
        private int concurrent;
        private int maxConcurrent;

        public Func<ExecutionCheckpoint, bool>? BlockWhen { get; set; }

        public Func<ExecutionCheckpoint, bool>? RefuseWhen { get; set; }

        public bool IgnoreCancellation { get; set; }

        public Func<ExecutionCheckpoint, bool>? ThrowWhen { get; set; }

        public int Arrived => Volatile.Read(ref this.arrived);

        public int Threw => Volatile.Read(ref this.threw);

        public int MaxConcurrent => Volatile.Read(ref this.maxConcurrent);

        public IReadOnlyList<ExecutionCheckpoint> Saved
        {
            get
            {
                lock (this.sync)
                {
                    return this.saved.ToList();
                }
            }
        }

        public void Release() => this.release.TrySetResult();

        public async Task<bool> SaveAsync(ExecutionCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            var now = Interlocked.Increment(ref this.concurrent);
            try
            {
                int seenMax;
                while (now > (seenMax = Volatile.Read(ref this.maxConcurrent)))
                {
                    Interlocked.CompareExchange(ref this.maxConcurrent, now, seenMax);
                }

                if (this.BlockWhen?.Invoke(checkpoint) == true)
                {
                    Interlocked.Increment(ref this.arrived);
                    await (this.IgnoreCancellation ? this.release.Task : this.release.Task.WaitAsync(cancellationToken)).ConfigureAwait(false);
                }

                if (this.ThrowWhen?.Invoke(checkpoint) == true)
                {
                    Interlocked.Increment(ref this.threw);
                    throw new IOException("the checkpoint store is down");
                }

                if (this.RefuseWhen?.Invoke(checkpoint) == true)
                {
                    return false;
                }

                lock (this.sync)
                {
                    this.saved.Add(checkpoint);
                }

                return true;
            }
            finally
            {
                Interlocked.Decrement(ref this.concurrent);
            }
        }
    }

    private sealed class CountingHistory : IExecutionHistoryRepository
    {
        private readonly ConcurrentQueue<ExecutionState> statuses = new();
        private readonly ConcurrentQueue<string> nodeRows = new();
        private int created;

        public int Created => Volatile.Read(ref this.created);

        public List<ExecutionState> StatusUpdates => this.statuses.ToList();

        public List<string> NodeRows => this.nodeRows.ToList();

        public Task<Guid> CreateExecutionAsync(ExecutionRecord record, CancellationToken ct = default)
        {
            Interlocked.Increment(ref this.created);
            return Task.FromResult(record.ExecutionId);
        }

        public Task UpdateExecutionStatusAsync(Guid executionId, ExecutionState state, DateTimeOffset? endTime = null, string? error = null, CancellationToken ct = default)
        {
            this.statuses.Enqueue(state);
            return Task.CompletedTask;
        }

        public Task<ExecutionRecord?> GetExecutionAsync(Guid executionId, CancellationToken ct = default)
            => Task.FromResult<ExecutionRecord?>(null);

        public Task<PagedResult<ExecutionRecord>> GetExecutionsForWorkflowAsync(Guid workflowId, ExecutionFilter filter, Pagination pagination, CancellationToken ct = default)
            => Task.FromResult(new PagedResult<ExecutionRecord>(new List<ExecutionRecord>(), 0, 1, 20));

        public Task RecordNodeExecutionAsync(NodeExecutionRecord nodeRecord, CancellationToken ct = default)
        {
            this.nodeRows.Enqueue(nodeRecord.NodeId);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<NodeExecutionRecord>> GetNodeExecutionsAsync(Guid executionId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<NodeExecutionRecord>>(new List<NodeExecutionRecord>());
    }

    private sealed class CountingStateStore : IExecutionStateStore
    {
        private int saves;

        public int Saves => Volatile.Read(ref this.saves);

        public Task SaveSnapshotAsync(WorkflowExecutionContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref this.saves);
            return Task.CompletedTask;
        }

        public Task<Option<WorkflowExecutionContext>> LoadSnapshotAsync(Guid executionId, CancellationToken cancellationToken = default)
            => Task.FromResult(Option<WorkflowExecutionContext>.None);

        public Task<bool> DeleteSnapshotAsync(Guid executionId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<IReadOnlyList<Guid>> ListSnapshotsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<Guid>>(new List<Guid>());
    }
}
