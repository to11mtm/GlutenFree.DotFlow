// <copyright file="ParkedRunTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using System.Text;
using Akka.Actor;
using FluentAssertions;
using LanguageExt;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Engine.Models;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Builtin.Flow;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Tests.Findings;
using Xunit;

/// <summary>
/// Plan 14, W4, in a real cluster with real executors and one database: a run with nothing but waits left leaves memory,
/// and goes on after an answer or a deadline, once.
/// </summary>
[Collection(ClusterCollection.Name)]
public sealed class ParkedRunTests : IAsyncLifetime
{
    private readonly Step before = new("before");
    private readonly Step after = new("after");
    private readonly Step late = new("late");
    private readonly Step second = new("second");
    private ClusterHarness harness = null!;

    public async Task InitializeAsync() => this.harness = await ClusterHarness.CreateAsync();

    public async Task DisposeAsync() => await this.harness.DisposeAsync();

    [Fact]
    public async Task ARunWithOnlyAWaitLeft_LeavesMemory_AndAnAnswerContinuesIt_ThroughAnyServer()
    {
        var (n1, n2) = (await this.NodeAsync("n1"), await this.NodeAsync("n2"));
        n1.Waits.ScanIsBlind = n2.Waits.ScanIsBlind = true;
        var run = await this.ParkedAsync(n1, Approval("2d"));

        (await this.harness.Ownership.GetAsync(run))!.Owner.Should().Be(IRunWaitStore.ParkedOwner);
        await ClusterHarness.Eventually(() => n1.Services.Drain.Active + n2.Services.Drain.Active == 0, 20, "nothing of it runs anywhere");
        await ClusterHarness.StaysFalse(() => this.harness.Starts.Count > 1, TimeSpan.FromSeconds(2), "recovery leaves it alone");
        (await n1.Supervisor.Ask<Status.Failure>(new GetWorkflowStatus(run), TimeSpan.FromSeconds(20))).Cause.Message.Should().Contain("not found");

        await this.AnswerAsync(run, "wait", tell: n2);

        await this.CompletedAsync(run);
        (this.before.Calls, this.after.Calls, this.late.Calls).Should().Be((1, 1, 0));
        this.after.Input.Should().Be("yes");
        this.harness.Starts.Should().HaveCount(2);
        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(run) is null, 30, "the row goes a moment after the end");
    }

    [Fact]
    public async Task ADeadline_WakesTheRun_AndSoDoesAnAnswerNobodyWasToldAbout()
    {
        var n1 = await this.NodeAsync("n1");
        var timed = await this.ParkedAsync(n1, Approval("2s"));
        var answered = await this.ParkedAsync(n1, Approval(null));

        await this.AnswerAsync(answered, "wait", tell: null);

        await this.CompletedAsync(timed);
        await this.CompletedAsync(answered);
        (this.before.Calls, this.after.Calls, this.late.Calls).Should().Be((2, 1, 1));
    }

    [Fact]
    public async Task WhenEveryServerStops_TheRunWaitsOn_AndRepeatsNothing()
    {
        // Not set to resume after a node failure: nothing was in flight, so that doesn't matter.
        var n1 = await this.NodeAsync("n1");
        var run = await this.ParkedAsync(n1, Approval("2d"));
        await n1.KillAsync();
        await this.AnswerAsync(run, "wait", tell: null);
        (await this.harness.History.GetExecutionAsync(run))!.State.Should().Be(ExecutionState.Waiting);

        await this.NodeAsync("later");

        await this.CompletedAsync(run);
        (this.before.Calls, this.after.Calls).Should().Be((1, 1));
    }

    [Fact]
    public async Task WhenTheServerThatRanItDies_TheRunIsNotTakenForAnOrphan()
    {
        var n1 = await this.NodeAsync("n1");
        var n2 = await this.NodeAsync("n2");
        var runs = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            runs.Add(await this.ParkedAsync(n1, Approval("2d")));
        }

        await n2.KillAsync();
        await ClusterHarness.Eventually(() => n1.System.AsCluster().State.Members.Count == 1, 60);
        await Task.Delay(TimeSpan.FromSeconds(4)); // the margin after a removal, and some scans

        foreach (var run in runs)
        {
            (await this.harness.History.GetExecutionAsync(run))!.State.Should().Be(ExecutionState.Waiting);
            await this.AnswerAsync(run, "wait", tell: n1);
        }

        foreach (var run in runs)
        {
            await this.CompletedAsync(run);
        }

        this.after.Calls.Should().Be(runs.Count);
    }

    // The workflow doesn't resume on failover, so what counts is whether a step had begun.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenTheServerThatTookItDies_TheRunGoesOn_UnlessAStepHadBegun(bool begun)
    {
        var nodes = new[] { await this.NodeAsync("n1"), await this.NodeAsync("n2"), await this.NodeAsync("n3") };
        var run = await this.ParkedAsync(nodes[0], Approval("2d"));
        var died = new TaskCompletionSource<TestNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var node in nodes)
        {
            node.Waits.AfterWake = () => died.TrySetResult(node) && !begun ? new TaskCompletionSource().Task : Task.CompletedTask;
        }

        this.after.DelayMs = begun ? 60_000 : 0;
        await this.AnswerAsync(run, "wait", tell: nodes[0]);
        var victim = await died.Task.WaitAsync(TimeSpan.FromSeconds(30));
        if (begun)
        {
            await ClusterHarness.Eventually(() => this.after.Calls == 1, 30);
        }

        await victim.KillAsync();

        await this.EndedAsync(run, begun ? ExecutionState.Failed : ExecutionState.Completed);
        (this.before.Calls, this.after.Calls).Should().Be((1, 1), "no step runs twice");
    }

    [Fact]
    public async Task ManyRequestsToWakeARun_ContinueItOnce()
    {
        var (n1, n2) = (await this.NodeAsync("n1"), await this.NodeAsync("n2"));
        var run = await this.ParkedAsync(n1, Approval("2d"));

        await this.AnswerAsync(run, "wait", tell: null);
        for (var i = 0; i < 30; i++)
        {
            (i % 2 == 0 ? n1 : n2).Region.Tell(new WakeExecution(run));
            (i % 2 == 0 ? n2 : n1).Supervisor.Tell(new WaitAnswered(run, "wait"));
        }

        await this.CompletedAsync(run);
        await ClusterHarness.StaysFalse(() => this.harness.Starts.Count > 2, TimeSpan.FromSeconds(2), "it is continued once");
        this.after.Calls.Should().Be(1);
    }

    [Fact]
    public async Task WaitsBesideAndBehindEachOther_ParkTheRunAgainAndAgain()
    {
        var n1 = await this.NodeAsync("n1");
        var definition = FindingDefs.Definition(
            new[] { this.before.Node(), Wait("first", "2d"), this.second.Node(), Wait("next", "2d"), Wait("other", null), this.after.Node() },
            new[]
            {
                FindingDefs.Edge("before", "output", "first", "input"), FindingDefs.Edge("before", "output", "other", "input"),
                FindingDefs.Edge("first", "received", "second", "input"), FindingDefs.Edge("second", "output", "next", "input"),
                FindingDefs.Edge("next", "received", "after", "input"), FindingDefs.Edge("other", "received", "after", "input"),
            });
        var run = await this.ParkedAsync(n1, definition);

        await this.AnswerAsync(run, "first", tell: n1);
        await ClusterHarness.Eventually(() => this.second.Calls == 1, 30);
        await this.WaitingAsync(run);
        await this.AnswerAsync(run, "next", tell: n1);
        await ClusterHarness.Eventually(() => this.harness.Starts.Count == 3, 30);
        await this.WaitingAsync(run);
        this.after.Calls.Should().Be(0, "the other wait is still open");
        await this.AnswerAsync(run, "other", tell: n1);

        await this.CompletedAsync(run);
        (this.before.Calls, this.second.Calls, this.after.Calls, this.harness.Starts.Count).Should().Be((1, 1, 1, 4));
    }

    [Fact]
    public async Task AParkedRun_CanBeCancelled_AndLiveViewersHearOfIt()
    {
        var n1 = await this.NodeAsync("n1");
        var run = await this.ParkedAsync(n1, Approval("2d"));
        var inbox = Inbox.Create(n1.System);
        n1.System.EventStream.Subscribe(inbox.Receiver, typeof(WorkflowFailed));

        n1.Supervisor.Tell(new CancelExecution(run, "ann"));

        ((WorkflowFailed)inbox.Receive(TimeSpan.FromSeconds(20))).Cancelled.Should().BeTrue();
        var record = (await this.harness.History.GetExecutionAsync(run))!;
        record.State.Should().Be(ExecutionState.Cancelled);
        record.Error.Should().Contain("ann");
        (await this.harness.Ownership.GetAsync(run)).Should().BeNull();
        (await this.AnswerAsync(run, "wait", tell: n1)).Should().Be(SignalResult.RunOver);
        this.after.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancelThatComesWhileTheRunIsBeingParked_IsNotLost(bool alreadyInTheStore)
    {
        var n1 = await this.NodeAsync("n1");
        var gate = Hold(n1, alreadyInTheStore, out var held);
        var run = await this.StartAsync(n1, Approval("2d"));
        await held.WaitAsync(TimeSpan.FromSeconds(30));

        n1.Supervisor.Tell(new CancelExecution(run));
        await Task.Delay(300);
        gate.SetResult();

        await this.EndedAsync(run, ExecutionState.Cancelled);
        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(run) is null, 30);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAnswerThatComesWhileTheRunIsBeingParked_IsNotLost(bool alreadyInTheStore)
    {
        var n1 = await this.NodeAsync("n1");
        n1.Waits.ScanIsBlind = true; // so that only the message can continue it
        var gate = Hold(n1, alreadyInTheStore, out var held);
        var run = await this.StartAsync(n1, Approval("2d"));
        await held.WaitAsync(TimeSpan.FromSeconds(30));

        await this.AnswerAsync(run, "wait", tell: n1);
        await Task.Delay(300);
        n1.Waits.BeforePark = n1.Waits.AfterPark = null;
        gate.SetResult();
        await this.CompletedAsync(run);
        this.after.Calls.Should().Be(1);
    }

    [Fact]
    public async Task AParkWhoseReplyIsLost_IsAskedForAgain_AndTheRunIsParkedOnce()
    {
        var n1 = await this.NodeAsync("n1");
        var lost = 2;
        n1.Waits.AfterPark = () => Interlocked.Decrement(ref lost) >= 0 ? throw new TimeoutException("the reply got lost") : Task.CompletedTask;

        var run = await this.ParkedAsync(n1, Approval("2d"));
        await ClusterHarness.Eventually(() => n1.Services.Drain.Active == 0, 20);
        await this.AnswerAsync(run, "wait", tell: n1);

        await this.CompletedAsync(run);
        (this.before.Calls, this.after.Calls).Should().Be((1, 1));
    }

    [Fact]
    public async Task AWakeWhoseReplyIsLost_PutsTheRunBack_AndItIsWokenAgain()
    {
        var n1 = await this.NodeAsync("n1");
        var run = await this.ParkedAsync(n1, Approval("2d"));
        var lost = 4; // more often than a run may be resumed without progress
        n1.Waits.AfterWake = () => Interlocked.Decrement(ref lost) >= 0 ? throw new TimeoutException("the reply got lost") : Task.CompletedTask;

        await this.AnswerAsync(run, "wait", tell: n1);

        await this.CompletedAsync(run);
        lost.Should().BeNegative();
        (this.before.Calls, this.after.Calls, this.harness.Starts.Count).Should().Be((1, 1, 2));
    }

    [Fact]
    public async Task AnEntityThatIsStoppedWhileItWakesTheRun_PutsItBack_AndNeverTakesItFromTheNextOne()
    {
        var n1 = await this.NodeAsync("n1");
        var run = await this.ParkedAsync(n1, Approval("2d"));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        n1.Waits.AfterWake = () => taken.TrySetResult() ? gate.Task : Task.CompletedTask; // only the first one
        this.after.DelayMs = 1500;
        await this.AnswerAsync(run, "wait", tell: n1);
        await taken.Task.WaitAsync(TimeSpan.FromSeconds(30));

        n1.System.ActorSelection($"/system/sharding/{ExecutionShards.TypeName}/{ExecutionShards.ShardId(run)}/{ExecutionShards.EntityId(run)}").Tell(PoisonPill.Instance);

        // The next entity of this run is on the same server, so the store can't tell the two apart. If it has the run by
        // now, the reply that comes late must not put it back.
        await Task.WhenAny(ClusterHarness.Eventually(() => this.after.Calls == 1, 5), Task.Delay(TimeSpan.FromSeconds(4)));
        gate.SetResult();

        await this.CompletedAsync(run);
        (this.after.Calls, this.harness.Starts.Count).Should().Be((1, 2), "no step runs twice, and recovery had nothing to fail");
    }

    [Fact]
    public async Task AValueThatCannotBeStored_FailsTheRunAtTheWait_AndIsNamed()
    {
        var n1 = await this.NodeAsync("n1");
        this.before.Output = new Version(1, 2);

        var run = await this.StartAsync(n1, Approval("2d"));

        await this.EndedAsync(run, ExecutionState.Failed);
        (await this.harness.History.GetExecutionAsync(run))!.Error.Should().Contain("can't be stored").And.Contain("'before'").And.Contain("System.Version");
    }

    [Fact]
    public async Task ACheckpointThatCannotBeRead_FailsTheRun_WithWhatHappened()
    {
        var n1 = await this.NodeAsync("n1");
        var run = await this.ParkedAsync(n1, Approval("2d"));
        await this.harness.Ownership.TrySaveCheckpointAsync(run, IRunWaitStore.ParkedOwner, 999, new byte[] { 9, 0, 0, 0 });

        await this.AnswerAsync(run, "wait", tell: n1);

        await this.EndedAsync(run, ExecutionState.Failed);
        (await this.harness.History.GetExecutionAsync(run))!.Error.Should().StartWith("The execution could not go on after its wait").And.Contain("another version");
    }

    [Fact]
    public async Task ARunWithADeadlineAtHand_StaysInMemory_AndOneThatResumesOnFailoverParksToo()
    {
        var n1 = await this.NodeAsync("n1", TimeSpan.FromSeconds(30));
        var near = await this.StartAsync(n1, Approval("20s"));
        await ClusterHarness.Eventually(async () => (await this.harness.History.GetNodeExecutionsAsync(near)).Count == 1, 30, "the step before the wait is done");
        var far = await this.ParkedAsync(n1, Approval("2d") with { ResumeOnFailover = true });

        (await this.harness.History.GetExecutionAsync(near))!.State.Should().Be(ExecutionState.Running);
        await this.AnswerAsync(near, "wait", tell: n1);
        await this.AnswerAsync(far, "wait", tell: n1);

        await this.CompletedAsync(near);
        await this.CompletedAsync(far);
        this.harness.Starts.Count(s => s.ExecutionId == near).Should().Be(1);
        (this.before.Calls, this.after.Calls).Should().Be((2, 2));
    }

    private static TaskCompletionSource Hold(TestNode node, bool alreadyInTheStore, out Task held)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Wait()
        {
            reached.TrySetResult();
            return gate.Task;
        }

        node.Waits.BeforePark = alreadyInTheStore ? null : Wait;
        node.Waits.AfterPark = alreadyInTheStore ? Wait : null;
        held = reached.Task;
        return gate;
    }

    // before → wait (received → after, timedOut → late)
    private WorkflowDefinition Approval(string? deadline) => FindingDefs.Definition(
        new[] { this.before.Node(), Wait("wait", deadline), this.after.Node(), this.late.Node() },
        new[]
        {
            FindingDefs.Edge("before", "output", "wait", "input"),
            FindingDefs.Edge("wait", "received", "after", "input"),
            FindingDefs.Edge("wait", "timedOut", "late", "input"),
        });

    private static NodeDefinition Wait(string id, string? deadline)
        => FindingDefs.Node(id, WaitModule.Id, deadline is null ? new[] { ("noDeadline", (object?)true) } : new[] { ("deadline", (object?)deadline) });

    private async Task<TestNode> NodeAsync(string name, TimeSpan? stayFor = null)
    {
        var node = await this.harness.AddNodeAsync(name, startSharding: false);
        node.Placement.WakeScanInterval = TimeSpan.FromMilliseconds(500);
        node.ExtraModules = new IWorkflowModule[] { this.before, this.after, this.late, this.second, new WaitModule() };
        node.RealExecutors = new ExecutorLifecycleOptions
        {
            TerminalGracePeriod = TimeSpan.Zero,
            RecordRetryDelay = TimeSpan.FromMilliseconds(100),
            ParkAhead = stayFor ?? TimeSpan.Zero,
        };
        node.StartSharding();
        return node;
    }

    private async Task<Guid> StartAsync(TestNode via, WorkflowDefinition definition) => (await this.harness.StartRunAsync(via, definition)).ExecutionId;

    private async Task<Guid> ParkedAsync(TestNode via, WorkflowDefinition definition)
    {
        var run = await this.StartAsync(via, definition);
        await this.WaitingAsync(run);
        return run;
    }

    private Task WaitingAsync(Guid run) => this.EndedAsync(run, ExecutionState.Waiting);

    private Task CompletedAsync(Guid run) => this.EndedAsync(run, ExecutionState.Completed);

    private async Task EndedAsync(Guid run, ExecutionState expected)
    {
        ExecutionRecord? record = null;
        await ClusterHarness.Eventually(
            async () => (record = await this.harness.History.GetExecutionAsync(run))?.State == expected || record?.State is ExecutionState.Completed or ExecutionState.Failed or ExecutionState.Cancelled,
            60,
            $"expected {expected}");
        record!.State.Should().Be(expected, "{0}", record.Error);
    }

    private async Task<SignalResult> AnswerAsync(Guid run, string node, TestNode? tell)
    {
        var result = await this.harness.Waits.SignalAsync(run, node, new ReversingProtector().Protect(Encoding.UTF8.GetBytes("\"yes\"")), Answerer.ByAddress, DateTimeOffset.UtcNow);
        tell?.Supervisor.Tell(new WaitAnswered(run, node));
        return result;
    }

    private sealed class Step(string id) : IWorkflowModule
    {
        private int calls;

        public int Calls => Volatile.Read(ref this.calls);

        public object? Input { get; private set; }

        public object? Output { get; set; } = "done";

        public int DelayMs { get; set; }

        public string ModuleId => "parked." + id;

        public string DisplayName => id;

        public string Category => "Test";

        public string Description => "a step";

        public string Icon => "s";

        public Version Version => new(1, 0);

        public ModuleSchema Schema => new(
            new[] { PortDefinition.Create<object>("input", isRequired: false) }.ToArr(),
            new[] { PortDefinition.Create<object>("output", isRequired: false) }.ToArr(),
            Arr<ModulePropertyDefinition>.Empty);

        public NodeDefinition Node() => FindingDefs.Node(id, this.ModuleId);

        public async Task<ModuleResult> ExecuteAsync(ModuleExecutionContext context, CancellationToken cancellationToken = default)
        {
            this.Input = context.Inputs.GetValueOrDefault("input");
            Interlocked.Increment(ref this.calls);
            await Task.Delay(this.DelayMs, cancellationToken);
            return ModuleResult.Ok(new Dictionary<string, object?> { ["output"] = this.Output });
        }
    }
}
