// <copyright file="SingleServerWaitTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.TestKit.Xunit2;
using FluentAssertions;
using LanguageExt;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Core.Abstractions;
using Workflow.Core.Models;
using Workflow.Engine.Actors;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Engine.Models;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Builtin.Flow;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Sqlite;
using Workflow.Tests.Engine.Cluster;
using Workflow.Tests.Findings;
using Xunit;

/// <summary>Plan 14, W5: waiting runs on a server without a cluster, with the real supervisor, executor and store.</summary>
public sealed class SingleServerWaitTests : TestKit, IAsyncLifetime
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(20);

    private readonly SqlitePersistenceProvider store = new(TestSqlite.InMemory());
    private readonly PassModule before = new("single.before");
    private readonly PassModule after = new("single.after");
    private readonly PassModule late = new("single.late");
    private readonly HeldWaits waits;

    public SingleServerWaitTests() => this.waits = new HeldWaits(() => this.store.RunWaits!);

    private IExecutionHistoryRepository History => this.store.ExecutionHistory;

    private IExecutionOwnershipStore Ownership => this.store.ExecutionOwnership!;

    public Task InitializeAsync() => this.store.InitializeAsync();

    public async Task DisposeAsync()
    {
        await this.Sys.Terminate(); // no scan may still use the store
        await this.store.DisposeAsync();
    }

    [Fact]
    public async Task ARunWithOnlyAWaitLeft_LeavesMemory_AndAnAnswerContinuesIt()
    {
        this.waits.ScanIsBlind = true;
        var supervisor = this.Supervisor();
        var run = await this.ParkedAsync(supervisor, Approval("2d"));

        (await this.Ownership.GetAsync(run))!.Owner.Should().Be(IRunWaitStore.ParkedOwner);
        await this.EventuallyAsync(() => !Children(supervisor).Any(), "its executor is gone");
        (await supervisor.Ask<Status.Failure>(new GetWorkflowStatus(run), Soon)).Cause.Message.Should().Contain("not found");

        await this.AnswerAsync(run);
        supervisor.Tell(new WaitAnswered(run, "wait"));

        await this.StateAsync(run, ExecutionState.Completed);
        (this.before.Calls, this.after.Calls, this.late.Calls).Should().Be((1, 1, 0));
        await this.EventuallyAsync(async () => await this.Ownership.GetAsync(run) is null, "a run that is over has no row");
    }

    [Fact]
    public async Task AfterARestart_AnAnswerAndADeadline_ContinueTheirRuns_AndNothingIsRepeated()
    {
        var first = this.Supervisor();
        var answered = await this.ParkedAsync(first, Approval("2d"));
        var timed = await this.ParkedAsync(first, Approval("3s"));
        this.Watch(first);
        this.Sys.Stop(first);
        this.ExpectTerminated(first, Soon);
        await this.AnswerAsync(answered);
        (await this.History.GetExecutionAsync(answered))!.State.Should().Be(ExecutionState.Waiting);

        this.Supervisor(); // a new process: another owner

        await this.StateAsync(answered, ExecutionState.Completed);
        await this.StateAsync(timed, ExecutionState.Completed);
        (this.before.Calls, this.after.Calls, this.late.Calls).Should().Be((2, 1, 1));
    }

    [Fact]
    public async Task ManyRequestsToWakeARun_ContinueItOnce()
    {
        var supervisor = this.Supervisor();
        var run = await this.ParkedAsync(supervisor, Approval("2d"));
        await this.AnswerAsync(run);

        for (var i = 0; i < 30; i++)
        {
            supervisor.Tell(i % 2 == 0 ? new WaitAnswered(run, "wait") : new WakeExecution(run));
        }

        await this.StateAsync(run, ExecutionState.Completed);
        await Task.Delay(500);
        this.after.Calls.Should().Be(1);
        this.waits.Wakes.Should().Be(1);
    }

    [Fact]
    public async Task WhileARunIsBeingTaken_NobodyIsToldThatItIsGone()
    {
        // The clean-up of an earlier process's runs asks this at the start, and fails a run that isn't there.
        var supervisor = this.Supervisor();
        var run = await this.ParkedAsync(supervisor, Approval("2d"));
        var gate = this.waits.HoldWake(out var taken);
        await this.AnswerAsync(run);
        await taken.WaitAsync(Soon);
        (await this.History.GetExecutionAsync(run))!.State.Should().Be(ExecutionState.Running, "it is taken, and no executor runs yet");

        var status = supervisor.Ask<object>(new GetWorkflowStatus(run), Soon);
        await Task.Delay(300);
        status.IsCompleted.Should().BeFalse();
        gate.SetResult();

        (await status).Should().BeOfType<WorkflowStatusResponse>();
        await this.StateAsync(run, ExecutionState.Completed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancel_IsNeverLost_WhileTheRunChangesHands(bool parking)
    {
        var supervisor = this.Supervisor();
        TaskCompletionSource gate;
        Guid run;
        if (parking)
        {
            gate = this.waits.HoldPark(out var held);
            run = await this.StartAsync(supervisor, Approval("2d"));
            await held.WaitAsync(Soon);
        }
        else
        {
            run = await this.ParkedAsync(supervisor, Approval("2d"));
            this.after.DelayMs = 60_000; // still busy when the cancel gets through
            gate = this.waits.HoldWake(out var held);
            await this.AnswerAsync(run);
            await held.WaitAsync(Soon);
        }

        supervisor.Tell(new CancelExecution(run, "ann"));
        await Task.Delay(300);
        gate.SetResult();

        await this.StateAsync(run, ExecutionState.Cancelled);
        await this.EventuallyAsync(async () => await this.Ownership.GetAsync(run) is null, "nothing is left of it");
    }

    [Fact]
    public async Task AParkedRun_CanBeCancelled_AndAnUnknownOneStaysUnknown()
    {
        var supervisor = this.Supervisor();
        var run = await this.ParkedAsync(supervisor, Approval("2d"));
        await this.EventuallyAsync(() => !Children(supervisor).Any(), "its executor is gone");
        this.Sys.EventStream.Subscribe(this.TestActor, typeof(WorkflowFailed));

        supervisor.Tell(new CancelExecution(run, "ann"));

        this.FishForMessage(m => m is WorkflowFailed { Cancelled: true } f && f.ExecutionId == run, Soon);
        (await this.History.GetExecutionAsync(run))!.State.Should().Be(ExecutionState.Cancelled);
        (await supervisor.Ask<Status.Failure>(new CancelExecution(Guid.NewGuid()), Soon)).Cause.Message.Should().Contain("not found");
    }

    [Fact]
    public async Task AWakeWhoseReplyIsLost_IsTriedAgain()
    {
        var supervisor = this.Supervisor();
        var run = await this.ParkedAsync(supervisor, Approval("2d"));
        this.waits.LoseWakes = 4;

        await this.AnswerAsync(run);

        await this.StateAsync(run, ExecutionState.Completed);
        this.waits.Wakes.Should().Be(5);
        this.after.Calls.Should().Be(1);
    }

    [Fact]
    public async Task ACheckpointThatCannotBeRead_FailsTheRun_WithWhatHappened()
    {
        var supervisor = this.Supervisor();
        var run = await this.ParkedAsync(supervisor, Approval("2d"));
        await this.Ownership.TrySaveCheckpointAsync(run, IRunWaitStore.ParkedOwner, 999, new byte[] { 9, 0, 0, 0 });

        await this.AnswerAsync(run);

        await this.StateAsync(run, ExecutionState.Failed);
        (await this.History.GetExecutionAsync(run))!.Error.Should().StartWith("The execution could not go on after its wait");
        await this.EventuallyAsync(async () => await this.Ownership.GetAsync(run) is null, "nothing is left of it");
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{"a":1,"a":2}""")]
    [InlineData("""["\ud800"]""")]
    public async Task AnAnswerThatNoRunCanUse_FailsTheRun(string answer)
    {
        // The endpoint refuses them. If one gets into the store, the run must not hang.
        var supervisor = this.Supervisor();
        var run = await this.ParkedAsync(supervisor, Approval("2d"));

        await this.store.RunWaits!.SignalAsync(run, "wait", new ReversingProtector().Protect(Encoding.UTF8.GetBytes(answer)), DateTimeOffset.UtcNow);

        await this.StateAsync(run, ExecutionState.Failed);
        (await this.History.GetExecutionAsync(run))!.Error.Should().Contain("is not JSON that a run can use");
    }

    [Fact]
    public async Task ARunWithoutAWait_HasNoRow()
    {
        var supervisor = this.Supervisor();
        this.before.DelayMs = 1000;
        var run = await this.StartAsync(supervisor, FindingDefs.Definition(new[] { FindingDefs.Node("before", this.before.ModuleId) }));

        await this.StateAsync(run, ExecutionState.Running);
        (await this.Ownership.GetAsync(run)).Should().BeNull("nothing changes for it");
        await this.StateAsync(run, ExecutionState.Completed);
    }

    private static IEnumerable<IActorRef> Children(IActorRef actor) => ((ActorRefWithCell)actor).Children;

    // before → wait (received → after, timedOut → late)
    private WorkflowDefinition Approval(string deadline) => FindingDefs.Definition(
        new[]
        {
            FindingDefs.Node("before", this.before.ModuleId), FindingDefs.Node("wait", WaitModule.Id, new[] { ("deadline", (object?)deadline) }),
            FindingDefs.Node("after", this.after.ModuleId), FindingDefs.Node("late", this.late.ModuleId),
        },
        new[]
        {
            FindingDefs.Edge("before", "output", "wait", "input"),
            FindingDefs.Edge("wait", "received", "after", "input"),
            FindingDefs.Edge("wait", "timedOut", "late", "input"),
        });

    private IActorRef Supervisor()
    {
        var services = FindingDefs.Services(new IWorkflowModule[] { this.before, this.after, this.late, new WaitModule() }, s =>
        {
            s.AddSingleton<WorkflowValidator>();
            s.AddSingleton(this.History);
            s.AddSingleton(new ExecutorLifecycleOptions { TerminalGracePeriod = TimeSpan.Zero, ParkAhead = TimeSpan.Zero, RecordRetryDelay = TimeSpan.FromMilliseconds(50) });
            s.AddSingleton(new LocalWaitServices
            {
                Waits = this.waits,
                Ownership = this.Ownership,
                History = this.History,
                Protector = new ReversingProtector(),
                Options = new ExecutionPlacementOptions { WakeScanInterval = TimeSpan.FromMilliseconds(300), RetryDelay = TimeSpan.FromMilliseconds(50) },
            });
        });
        return this.Sys.ActorOf(WorkflowSupervisor.Props(services));
    }

    private async Task<Guid> StartAsync(IActorRef supervisor, WorkflowDefinition definition)
        => (await supervisor.Ask<WorkflowInstanceCreated>(new CreateWorkflowInstance(definition.Id, definition, HashMap<string, object?>.Empty), Soon)).ExecutionId;

    private async Task<Guid> ParkedAsync(IActorRef supervisor, WorkflowDefinition definition)
    {
        var run = await this.StartAsync(supervisor, definition);
        await this.StateAsync(run, ExecutionState.Waiting);
        return run;
    }

    private Task<SignalResult> AnswerAsync(Guid run)
        => this.store.RunWaits!.SignalAsync(run, "wait", new ReversingProtector().Protect(Encoding.UTF8.GetBytes("\"yes\"")), DateTimeOffset.UtcNow);

    private Task StateAsync(Guid run, ExecutionState expected)
        => this.EventuallyAsync(async () => (await this.History.GetExecutionAsync(run))?.State == expected, $"{run} should be {expected}");

    private Task EventuallyAsync(Func<bool> condition, string because) => this.EventuallyAsync(() => Task.FromResult(condition()), because);

    private Task EventuallyAsync(Func<Task<bool>> condition, string because)
        => this.AwaitConditionAsync(condition, Soon, TimeSpan.FromMilliseconds(50), because);

    // The real store, with moments that can be held open.
    private sealed class HeldWaits(Func<IRunWaitStore> inner) : IRunWaitStore
    {
        private Func<Task>? afterPark;
        private Func<Task>? afterWake;
        private int wakes;

        public bool ScanIsBlind { get; set; }

        public int LoseWakes { get; set; }

        public int Wakes => Volatile.Read(ref this.wakes);

        public TaskCompletionSource HoldPark(out Task held) => Hold(w => this.afterPark = w, out held);

        public TaskCompletionSource HoldWake(out Task held) => Hold(w => this.afterWake = w, out held);

        public async Task<ParkResult> TryParkAsync(ParkedRun run, CancellationToken ct = default)
        {
            var result = await inner().TryParkAsync(run, ct);
            await (this.afterPark?.Invoke() ?? Task.CompletedTask);
            return result;
        }

        public Task<SignalResult> SignalAsync(Guid executionId, string nodeId, byte[] payload, DateTimeOffset at, CancellationToken ct = default)
            => inner().SignalAsync(executionId, nodeId, payload, at, ct);

        public Task<WaitOutcome?> SettleAsync(Guid executionId, string owner, string nodeId, bool timeOut, DateTimeOffset now, CancellationToken ct = default)
            => inner().SettleAsync(executionId, owner, nodeId, timeOut, now, ct);

        public async Task<bool> TryWakeAsync(Guid executionId, string owner, CancellationToken ct = default)
        {
            var woken = await inner().TryWakeAsync(executionId, owner, ct);
            if (!woken)
            {
                return false;
            }

            Interlocked.Increment(ref this.wakes);
            await (this.afterWake?.Invoke() ?? Task.CompletedTask);
            return this.LoseWakes-- > 0 ? throw new TimeoutException("the reply got lost") : true;
        }

        public Task<bool> TryReturnAsync(Guid executionId, string owner, CancellationToken ct = default) => inner().TryReturnAsync(executionId, owner, ct);

        public async Task<IReadOnlyList<Guid>> FindDueAsync(DateTimeOffset now, int limit, CancellationToken ct = default)
            => this.ScanIsBlind ? Array.Empty<Guid>() : await inner().FindDueAsync(now, limit, ct);

        public Task<IReadOnlyList<RunWait>> ListOpenAsync(Guid executionId, CancellationToken ct = default) => inner().ListOpenAsync(executionId, ct);

        private static TaskCompletionSource Hold(Action<Func<Task>> set, out Task held)
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            set(() =>
            {
                reached.TrySetResult();
                return gate.Task;
            });
            held = reached.Task;
            return gate;
        }
    }

    private sealed class PassModule(string moduleId) : IWorkflowModule
    {
        private int calls;

        public int Calls => Volatile.Read(ref this.calls);

        public int DelayMs { get; set; }

        public string ModuleId => moduleId;

        public string DisplayName => moduleId;

        public string Category => "Test";

        public string Description => "a step";

        public string Icon => "s";

        public Version Version => new(1, 0);

        public ModuleSchema Schema => new(
            new[] { PortDefinition.Create<object>("input", isRequired: false) }.ToArr(),
            new[] { PortDefinition.Create<object>("output", isRequired: false) }.ToArr(),
            Arr<ModulePropertyDefinition>.Empty);

        public async Task<ModuleResult> ExecuteAsync(ModuleExecutionContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref this.calls);
            await Task.Delay(this.DelayMs, cancellationToken);
            return ModuleResult.Ok(new Dictionary<string, object?> { ["output"] = "done" });
        }
    }
}
