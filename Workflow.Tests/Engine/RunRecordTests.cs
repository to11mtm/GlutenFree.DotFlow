// <copyright file="RunRecordTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.TestKit.Xunit2;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Core.Models;
using Workflow.Engine.Actors;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Engine.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Tests.Findings;
using Workflow.Tests.Persistence;
using Xunit;

/// <summary>Plan 13, G3: no node runs before the record says who has the run, and no run is left without an end.</summary>
public sealed class RunRecordTests : TestKit
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    private readonly FlakyHistory history = new();
    private readonly PassModule node = new("record.a");
    private readonly Guid id = Guid.NewGuid();

    private ExecutorLifecycleOptions options = new()
    {
        TerminalGracePeriod = TimeSpan.Zero,
        PersistenceAckTimeout = TimeSpan.FromMilliseconds(100),
        RecordRetryDelay = TimeSpan.FromMilliseconds(100),
        RecordRetryMaxDelay = TimeSpan.FromMilliseconds(100),
        BeginTimeLimit = TimeSpan.FromSeconds(30),
    };

    [Fact]
    public async Task OfTwoExecutorsWithOneId_OneRunsTheNodes_AndTheOtherStartsNone()
    {
        await this.AcceptAsync();
        var left = this.CreateTestProbe();
        this.Sys.EventStream.Subscribe(left.Ref, typeof(ExecutionLeftNode));
        var executors = new[] { this.Executor(), this.Executor() };
        Array.ForEach(executors, e => this.Watch(e));

        Array.ForEach(executors, e => e.Tell(new StartExecution(this.id)));

        this.ExpectTerminated(executors);
        this.node.Calls.Should().Be(1);
        this.history[this.id]!.State.Should().Be(ExecutionState.Completed);
        this.history.Ends.Should().ContainSingle(because: "the executor that didn't get the run writes nothing");
        left.ExpectMsg<ExecutionLeftNode>(Soon).ExecutionId.Should().Be(this.id);
        left.ExpectNoMsg(TimeSpan.FromMilliseconds(200));
    }

    [Fact]
    public async Task WhileTheStartCannotBeRecorded_NoNodeRuns_AndItRunsOnceItCan()
    {
        await this.AcceptAsync();
        this.history.FailBegins = int.MaxValue;
        var executor = this.Watch(this.Executor());

        executor.Tell(new StartExecution(this.id));
        await this.AwaitConditionAsync(() => Task.FromResult(this.history.BeginAttempts >= 3), Soon);
        this.node.Calls.Should().Be(0);
        this.history.FailBegins = 0;

        this.ExpectTerminated(executor);
        this.node.Calls.Should().Be(1);
        this.history[this.id]!.State.Should().Be(ExecutionState.Completed);
    }

    [Fact]
    public async Task ABeginWhoseAnswerIsLost_IsNotTakenForAnotherExecutor()
    {
        await this.AcceptAsync();
        this.history.LoseBeginAnswers = 1;
        var executor = this.Watch(this.Executor());

        executor.Tell(new StartExecution(this.id));

        this.ExpectTerminated(executor);
        this.node.Calls.Should().Be(1);
        this.history[this.id]!.State.Should().Be(ExecutionState.Completed);
    }

    [Fact]
    public async Task ARunWhoseStartIsNeverRecorded_GivesUp_AndFailsWithoutRunningANode()
    {
        this.options = this.options with { BeginTimeLimit = TimeSpan.FromMilliseconds(350) };
        await this.AcceptAsync();
        this.history.FailBegins = int.MaxValue;
        var executor = this.Watch(this.Executor());

        executor.Tell(new StartExecution(this.id));

        this.ExpectTerminated(executor);
        this.node.Calls.Should().Be(0);
        var record = this.history[this.id]!;
        record.State.Should().Be(ExecutionState.Failed);
        record.Error.Should().Contain("not started").And.Contain("history is down");
    }

    [Fact]
    public async Task WhenTheDatabaseFailsAtTheEnd_TheExecutorStays_AndTheRunIsRecordedAsCompleted()
    {
        await this.AcceptAsync();
        this.history.FailEnds = int.MaxValue;
        var executor = this.Watch(this.Executor());

        executor.Tell(new StartExecution(this.id));

        // Well past the time after which a hung write no longer keeps an executor.
        await this.AwaitConditionAsync(() => Task.FromResult(this.history.EndAttempts >= 6), Soon);
        this.history[this.id]!.State.Should().Be(ExecutionState.Running);
        executor.Tell(new GetWorkflowStatus(this.id));
        this.ExpectMsg<WorkflowStatusResponse>(Soon).State.Should().Be(ExecutionState.Completed);
        this.history.FailEnds = 0;

        this.ExpectTerminated(executor);
        this.history[this.id]!.State.Should().Be(ExecutionState.Completed);
    }

    [Fact]
    public async Task ARunCancelledWhileItsStartIsBeingRecorded_EndsAsCancelled_AndRunsNothing()
    {
        await this.AcceptAsync();
        var gate = this.history.BeginGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = this.Watch(this.Executor());
        executor.Tell(new StartExecution(this.id));
        await this.AwaitConditionAsync(() => Task.FromResult(this.history.BeginAttempts == 1), Soon);

        executor.Tell(new CancelExecution(this.id, "ann"));
        executor.Tell(new GetWorkflowStatus(this.id));
        this.ExpectMsg<WorkflowStatusResponse>(Soon).State.Should().Be(ExecutionState.Cancelled);
        this.history.Ends.Should().BeEmpty(because: "the end waits for the begin that is under way");
        gate.SetResult();

        this.ExpectTerminated(executor);
        this.node.Calls.Should().Be(0);
        var record = this.history[this.id]!;
        (record.State, record.Error).Should().Be((ExecutionState.Cancelled, "Cancelled by ann"));
    }

    [Fact]
    public async Task ARunThatWasGivenUpBeforeItBegan_DoesNotRun_AndKeepsItsEnd()
    {
        await this.AcceptAsync(DateTimeOffset.UtcNow.AddMinutes(-6));
        (await LeftBehindRuns.FailNeverStartedAsync(this.history, LeftBehindRuns.DefaultPendingLimit)).Should().Equal(this.id);
        var executor = this.Watch(this.Executor());

        executor.Tell(new StartExecution(this.id));

        this.ExpectTerminated(executor);
        this.node.Calls.Should().Be(0);
        var record = this.history[this.id]!;
        (record.State, record.Error).Should().Be((ExecutionState.Failed, LeftBehindRuns.NeverStarted));
    }

    [Fact]
    public async Task ARunRefusedByTheExecutor_EndsAsFailed_WithTheReason()
    {
        await this.AcceptAsync();
        var badPort = FindingDefs.Definition(
            new[] { FindingDefs.Node("a", "record.a"), FindingDefs.Node("b", "record.a") },
            new[] { FindingDefs.Edge("a", "nosuchport", "b", "input") });
        var executor = this.Watch(this.Executor(badPort));

        executor.Tell(new StartExecution(this.id));

        this.ExpectTerminated(executor);
        this.node.Calls.Should().Be(0);
        this.history.Begins.Should().BeEmpty();
        var record = this.history[this.id]!;
        record.State.Should().Be(ExecutionState.Failed);
        record.Error.Should().Contain("nosuchport");
    }

    [Fact]
    public async Task OnlyRunsThatArePendingForTooLong_AreFailedAsNeverStarted()
    {
        var now = DateTimeOffset.UtcNow;
        await this.AcceptAsync(now.AddMinutes(-4));
        var running = Guid.NewGuid();
        this.history[running] = new ExecutionRecord(running, Guid.NewGuid(), ExecutionState.Running, now.AddHours(-1));

        (await LeftBehindRuns.FailNeverStartedAsync(this.history, LeftBehindRuns.DefaultPendingLimit)).Should().BeEmpty();

        (this.history[this.id]!.State, this.history[running]!.State).Should().Be((ExecutionState.Pending, ExecutionState.Running));
    }

    private Task AcceptAsync(DateTimeOffset? at = null)
        => this.history.AcceptExecutionAsync(new ExecutionRecord(this.id, Guid.NewGuid(), ExecutionState.Pending, at ?? DateTimeOffset.UtcNow));

    private IActorRef Executor(WorkflowDefinition? definition = null)
    {
        definition ??= FindingDefs.Definition(new[] { FindingDefs.Node("a", "record.a") }, Array.Empty<ConnectionDefinition>());
        var services = FindingDefs.Services(new[] { this.node }, s =>
        {
            s.AddSingleton(this.options);
            s.AddSingleton<IExecutionHistoryRepository>(this.history);
        });
        return this.Sys.ActorOf(WorkflowExecutor.Props(this.id, definition, new Dictionary<string, object?>(), services));
    }

    private void ExpectTerminated(params IActorRef[] executors)
    {
        var gone = executors.Select(_ => this.FishForMessage<Terminated>(_ => true, Soon).ActorRef).ToArray();
        gone.Should().BeEquivalentTo(executors);
    }

    /// <summary>A history whose database is away for a while.</summary>
    private sealed class FlakyHistory : InMemoryExecutionHistory
    {
        private int beginAttempts;
        private int endAttempts;

        public volatile int FailBegins;

        public volatile int FailEnds;

        /// <summary>How many begins are written, but answered with a failure.</summary>
        public volatile int LoseBeginAnswers;

        public TaskCompletionSource? BeginGate { get; set; }

        public int BeginAttempts => Volatile.Read(ref this.beginAttempts);

        public int EndAttempts => Volatile.Read(ref this.endAttempts);

        public override async Task<bool> BeginExecutionAsync(ExecutionRecord record, CancellationToken ct = default)
        {
            Interlocked.Increment(ref this.beginAttempts);
            if (this.BeginGate is { } gate)
            {
                await gate.Task;
            }

            Fail(ref this.FailBegins);
            var result = await base.BeginExecutionAsync(record, ct);
            Fail(ref this.LoseBeginAnswers);
            return result;
        }

        public override Task<EndExecutionResult> EndExecutionAsync(
            Guid executionId, ExecutionState state, DateTimeOffset endTime, string? error = null, ExecutionState? onlyFrom = null, CancellationToken ct = default)
        {
            Interlocked.Increment(ref this.endAttempts);
            Fail(ref this.FailEnds);
            return base.EndExecutionAsync(executionId, state, endTime, error, onlyFrom, ct);
        }

        private static void Fail(ref int count)
        {
            if (count > 0)
            {
                Interlocked.Decrement(ref count);
                throw new TimeoutException("history is down");
            }
        }
    }
}
