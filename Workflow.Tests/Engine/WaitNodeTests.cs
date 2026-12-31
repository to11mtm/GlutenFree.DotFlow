// <copyright file="WaitNodeTests.cs" company="GlutenFree">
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
using Akka.TestKit;
using Akka.TestKit.Xunit2;
using FluentAssertions;
using LanguageExt;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Workflow.Core.Abstractions;
using Workflow.Core.Models;
using Workflow.Engine.Actors;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Engine.Models;
using Workflow.Engine.Services;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Builtin.Flow;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Sqlite;
using Workflow.Tests.Engine.Cluster;
using Workflow.Tests.Findings;
using Xunit;

/// <summary>Plan 14, W3: a node that waits, in the executor, with the real store of waits.</summary>
public sealed class WaitNodeTests : TestKit, IAsyncLifetime
{
    private const string Owner = "node:1#1";
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Never = TimeSpan.FromHours(1);

    private readonly SqlitePersistenceProvider store = new(TestSqlite.InMemory());
    private readonly ReversingProtector protector = new();
    private readonly Guid id = Guid.NewGuid();
    private readonly Dictionary<string, Step> steps = new();
    private readonly CountingWait wait = new();
    private Func<IRunWaits, IRunWaits?> waits = w => w;
    private TimeSpan poll = Never;

    // These tests are about a run that stays in memory, unless they say otherwise.
    private TimeSpan stay = TimeSpan.FromDays(100_000);

    private IRunWaitStore Store => this.store.RunWaits!;

    public async Task InitializeAsync()
    {
        await this.store.InitializeAsync();
        await this.store.ExecutionHistory.AcceptExecutionAsync(new ExecutionRecord(this.id, Guid.NewGuid(), ExecutionState.Pending, DateTimeOffset.UtcNow));
        await this.store.ExecutionOwnership!.TryCreateAsync(this.id, Guid.NewGuid(), Owner, resumable: true);
    }

    public async Task DisposeAsync() => await this.store.DisposeAsync();

    [Fact]
    public async Task TheTypeAndTheBegin_AreStoredWithTheFirstQuestion_AndTheTypeSaysWhoMayAnswer()
    {
        await this.store.WaitTypes!.SaveAsync(new WaitType("refund", null, new[] { new WaitResponder(WaitResponderKinds.Role, "Approver") }, new[] { WaitWays.Api }));
        var (executor, probe) = this.Launch(this.Approval("2d", "refund"));
        await this.WaitingAsync(executor);
        await this.AwaitAssertAsync(async () => (await this.Store.GetTypeAsync(this.id, "approval")).Should().Be("refund"), Soon);

        var open = (await this.Store.ListAsync(new WaitFilter(ExecutionId: this.id), new Pagination(1, 10))).Items.Single();

        open.Type.Should().Be("refund");
        open.Deadline.Should().BeCloseTo(DateTimeOffset.UtcNow.AddDays(2), TimeSpan.FromMinutes(1));
        open.Since.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        (await this.AnswerAsync("1")).Should().Be(SignalResult.NotAllowed);
        (await this.Store.SignalAsync(this.id, "approval", this.protector.Protect("1"u8.ToArray()), Answerer.SignedIn("ann", new[] { "Approver" }), DateTimeOffset.UtcNow))
            .Should().Be(SignalResult.Stored);
        executor.Tell(new WaitAnswered(this.id, "approval"));
        this.Completed(probe);
    }

    // The checkpoint can be written before the store has heard of the wait. Nothing in it says the type.
    [Fact]
    public async Task ARunThatGoesOnElsewhere_BeforeItsWaitWasStored_StillKnowsTheType()
    {
        var away = new Flaky { Failures = int.MaxValue };
        this.waits = away.Around;
        var sink = new Sink();
        var definition = this.Approval("2d", "refund");
        var (first, _) = this.Launch(definition, sink);
        await this.WaitingAsync(first);
        await this.AwaitAssertAsync(() => sink.Last!.Waits.Should().ContainKey("approval"), Soon);
        (await this.Store.GetTypeAsync(this.id, "approval")).Should().BeNull("that is what this is about");
        this.Sys.Stop(first);

        this.waits = w => w;
        var (second, _) = this.Launch(definition, sink, sink.Last);
        await this.AwaitAssertAsync(async () => (await this.Store.GetTypeAsync(this.id, "approval")).Should().Be("refund"), Soon);
        (await this.AnswerAsync("1")).Should().Be(SignalResult.NotAllowed, "there is no such type here");
        this.Sys.Stop(second);
    }

    [Fact]
    public async Task AnAnswer_LetsTheRunGoOn_ThroughReceived_WithItsValue()
    {
        var (executor, probe) = this.Launch(this.Approval("2d"));
        await this.WaitingAsync(executor);
        this.steps["beside"].Calls.Should().Be(1, "a branch beside the wait goes on");
        this.Sys.ActorSelection(executor.Path / "node-approval").ResolveOne(TimeSpan.FromSeconds(2)).Invoking(t => t.GetAwaiter().GetResult())
            .Should().Throw<ActorNotFoundException>("nothing runs for a node that waits");
        ExpectNoEnd(probe, TimeSpan.FromMilliseconds(400));

        await this.AnswerAsync("""{"approved":true,"by":["ann"]}""");
        executor.Tell(new WaitAnswered(this.id, "approval"));

        var done = this.Completed(probe);
        this.steps["yes"].Calls.Should().Be(1);
        this.steps["late"].Calls.Should().Be(0);
        var received = this.steps["yes"].Input.Should().BeAssignableTo<IReadOnlyDictionary<string, object?>>().Subject;
        received["approved"].Should().Be(true);
        done.Outputs.Should().NotBeEmpty();
        NodeExecutionRecord? record = null; // written beside the run, so it can come a moment after its end
        await this.AwaitConditionAsync(
            async () => (record = (await this.store.ExecutionHistory.GetNodeExecutionsAsync(this.id)).SingleOrDefault(n => n.NodeId == "approval")) is not null,
            TimeSpan.FromSeconds(20));
        record!.State.Should().Be(NodeExecutionState.Completed);
        record.Outputs!.Keys.Should().BeEquivalentTo("received", "receivedAt", "answeredBy");
        record.Duration.Should().BeGreaterThan(TimeSpan.FromMilliseconds(300), "it says how long the wait was");
    }

    [Fact]
    public async Task WithoutAnAnswer_TheDeadlineEndsTheWait_AndALaterAnswerIsRefused()
    {
        var (_, probe) = this.Launch(this.Approval("0.3s"));

        this.Completed(probe);

        (this.steps["yes"].Calls, this.steps["late"].Calls).Should().Be((0, 1));
        this.steps["late"].Input.Should().BeOfType<DateTimeOffset>();
        (await this.AnswerAsync("true")).Should().BeOneOf(SignalResult.TimedOut, SignalResult.RunOver);
    }

    [Fact]
    public async Task AnAnswerThatCameBeforeTheWait_Counts()
    {
        await this.AnswerAsync("\"early\"");

        var (_, probe) = this.Launch(this.Approval("2d"));

        this.Completed(probe);
        this.steps["yes"].Input.Should().Be("early");
    }

    [Fact]
    public async Task AnAnswerNobodyToldTheRunAbout_IsFoundAnyway()
    {
        this.poll = TimeSpan.FromMilliseconds(200);
        var (executor, probe) = this.Launch(this.Approval("4000d"));
        await this.WaitingAsync(executor);

        await this.AnswerAsync("1");

        this.Completed(probe);
        this.steps["yes"].Calls.Should().Be(1);
    }

    [Fact]
    public async Task ADeadlineFarAway_IsNoProblem_AndMessagesAboutNothingChangeNothing()
    {
        var (executor, probe) = this.Launch(this.Approval("4000d"));
        await this.WaitingAsync(executor);

        for (var i = 0; i < 20; i++)
        {
            executor.Tell(new WaitAnswered(this.id, "approval"));
            executor.Tell(new WaitAnswered(this.id, "beside"));
        }

        ExpectNoEnd(probe, TimeSpan.FromMilliseconds(500));
        (await this.StatusAsync(executor)).NodeStates["approval"].Should().Be(NodeExecutionState.Waiting);
    }

    [Fact]
    public async Task ARunThatIsCancelledWhileItWaits_Ends()
    {
        var (executor, probe) = this.Launch(this.Approval("2d"));
        await this.WaitingAsync(executor);

        executor.Tell(new CancelExecution(this.id));

        probe.FishForMessage(m => m is NodeStateChanged { NodeId: "approval", NewState: NodeExecutionState.Cancelled }, Soon);
        ((WorkflowFailed)probe.FishForMessage(m => m is WorkflowFailed, Soon)).Cancelled.Should().BeTrue();
        (await this.StatusAsync(executor)).NodeStates["approval"].Should().Be(NodeExecutionState.Cancelled);
        await this.AwaitAssertAsync(async () => (await this.AnswerAsync("1")).Should().Be(SignalResult.RunOver), Soon);
    }

    [Fact]
    public async Task APausedRun_TakesTheAnswer_ButStartsNothingUntilItGoesOn()
    {
        var (executor, probe) = this.Launch(this.Approval("2d"));
        await this.WaitingAsync(executor);
        executor.Tell(new PauseExecution(this.id));
        executor.Tell(new ResumeExecution(this.id));
        executor.Tell(new PauseExecution(this.id));
        await this.AnswerAsync("1");
        executor.Tell(new WaitAnswered(this.id, "approval"));
        await this.AwaitAssertAsync(async () => (await this.StatusAsync(executor)).NodeStates["approval"].Should().Be(NodeExecutionState.Completed), Soon);
        this.steps["yes"].Calls.Should().Be(0);

        executor.Tell(new ResumeExecution(this.id));

        this.Completed(probe);
        this.steps["yes"].Calls.Should().Be(1);
        this.wait.Calls.Should().Be(1, "going on after a pause doesn't start the wait again");
    }

    [Fact]
    public void AServerThatKeepsNoWaits_FailsTheNode_AndSaysWhatIsMissing()
    {
        this.waits = _ => null;

        var (_, probe) = this.Launch(this.Approval("2d"));

        this.Failed(probe).Should().Contain("'approval' can't wait").And.Contain("SQLite or Postgres");
    }

    [Fact]
    public void AWaitInsideALoop_FailsTheRun_EvenIfTheValidatorMissedIt()
    {
        var definition = FindingDefs.Definition(
            new[] { FindingDefs.Node("loop", "builtin.loop.foreach", new (string, object?)[] { ("collection", new[] { 1 }) }), this.WaitNode("2d"), this.Node("after") },
            new[] { FindingDefs.Edge("loop", "loopBody", "approval", "input"), FindingDefs.Edge("loop", "done", "after", "input") });

        this.Failed(this.Launch(definition).Probe).Should().Contain("only at the top level");
    }

    [Fact]
    public async Task ARunThatIsContinuedElsewhere_GoesOnWaiting_AndRepeatsNothing()
    {
        var sink = new Sink();
        var definition = this.Approval("2d");
        var (executor, _) = this.Launch(definition, sink);
        await this.WaitingAsync(executor);
        await this.AwaitAssertAsync(() => sink.Last!.Waits.Keys.Should().Equal("approval"), Soon);
        await this.AwaitAssertAsync(() => sink.Last!.CompletedNodes.Should().Contain("beside"), Soon);
        var checkpoint = sink.Last!;
        checkpoint.StartedNodes.Should().NotContain("approval");
        checkpoint.NotResumableReason.Should().BeNull();
        checkpoint.Waits["approval"].Should().BeCloseTo(DateTimeOffset.UtcNow.AddDays(2), TimeSpan.FromMinutes(1));
        this.Watch(executor);
        this.Sys.Stop(executor);
        this.ExpectTerminated(executor, Soon);

        var (again, probe) = this.Launch(definition, new Sink(), checkpoint);
        await this.WaitingAsync(again);
        await this.AnswerAsync("1");
        again.Tell(new WaitAnswered(this.id, "approval"));

        this.Completed(probe);
        this.wait.Calls.Should().Be(1, "a wait goes on, it isn't started again");
        (this.steps["start"].Calls, this.steps["beside"].Calls, this.steps["yes"].Calls).Should().Be((1, 1, 1));
    }

    [Fact]
    public async Task ADeadlineThatPassedWhileNobodyRanTheRun_EndsTheWaitAtOnce()
    {
        var sink = new Sink();
        var definition = this.Approval("2d");
        var (executor, _) = this.Launch(definition, sink);
        await this.AwaitAssertAsync(() => sink.Last!.Waits.Keys.Should().Equal("approval"), Soon);
        await this.AwaitAssertAsync(() => sink.Last!.CompletedNodes.Should().Contain("beside"), Soon);
        this.Watch(executor);
        this.Sys.Stop(executor);
        this.ExpectTerminated(executor, Soon);
        var late = sink.Last! with { Waits = new Dictionary<string, DateTimeOffset?> { ["approval"] = DateTimeOffset.UtcNow.AddDays(-1) } };

        this.Completed(this.Launch(definition, new Sink(), late).Probe);

        (this.steps["yes"].Calls, this.steps["late"].Calls).Should().Be((0, 1));
    }

    [Fact]
    public async Task ACheckpointWithAWaitThatCannotHaveBeenReached_IsRefused()
    {
        var sink = new Sink();
        var definition = this.Approval("2d");
        var (executor, _) = this.Launch(definition, sink);
        await this.AwaitAssertAsync(() => sink.Last!.Waits.Keys.Should().Equal("approval"), Soon);
        this.Watch(executor);
        this.Sys.Stop(executor);
        this.ExpectTerminated(executor, Soon);

        var corrupt = sink.Last! with { CompletedNodes = Array.Empty<string>(), StartedNodes = Array.Empty<string>() };

        this.Failed(this.Launch(definition, new Sink(), corrupt).Probe).Should().Contain("'approval' is to run, but 'start' before it hasn't finished");
    }

    [Fact]
    public async Task WhileTheStoreIsAway_TheRunKeepsWaiting_AndAsksAgain()
    {
        var flaky = new Flaky();
        this.waits = w => flaky.Around(w);
        await this.AnswerAsync("1");
        flaky.Failures = 3;

        this.Completed(this.Launch(this.Approval("2d")).Probe);

        flaky.Asked.Should().Be(4);
    }

    [Fact]
    public async Task ARunThatBelongsToAnotherServerByNow_StopsWithoutAnEnd()
    {
        var (executor, probe) = this.Launch(this.Approval("2d"));
        await this.WaitingAsync(executor);
        await this.store.ExecutionOwnership!.TryClaimAsync(this.id, Owner, "node:2#2");
        this.Watch(executor);

        executor.Tell(new WaitAnswered(this.id, "approval"));

        this.ExpectTerminated(executor, Soon);
        (await this.store.ExecutionHistory.GetExecutionAsync(this.id))!.State.Should().Be(ExecutionState.Running);
    }

    [Theory]
    [InlineData("not json", "is not JSON")]
    [InlineData(null, "can't be decrypted")]
    public async Task AnAnswerThatCannotBeRead_FailsTheNode(string? answer, string problem)
    {
        if (answer is null)
        {
            this.waits = w => new RunWaits(this.Store, this.id, Owner, new Broken(), ExecutionCheckpointCodec.Default);
        }

        await this.AnswerAsync(answer ?? "1");

        this.Failed(this.Launch(this.Approval("2d")).Probe).Should().Contain(problem);
    }

    [Fact]
    public async Task ConditionsOnTheAnswer_DecideTheWay()
    {
        var definition = FindingDefs.Definition(
            new[] { this.WaitNode("2d"), this.Node("approved"), this.Node("rejected") },
            new[]
            {
                FindingDefs.Edge("approval", "received", "approved", "input", "value == 'yes'"),
                FindingDefs.Edge("approval", "received", "rejected", "input", "value != 'yes'"),
            });
        await this.AnswerAsync("\"no\"");

        this.Completed(this.Launch(definition).Probe);

        (this.steps["approved"].Calls, this.steps["rejected"].Calls).Should().Be((0, 1));
    }

    // start → approval (received → yes, timedOut → late), and start → beside
    private WorkflowDefinition Approval(string? deadline, string? type = null) => FindingDefs.Definition(
        new[] { this.Node("start"), this.WaitNode(deadline, type), this.Node("beside"), this.Node("yes"), this.Node("late") },
        new[]
        {
            FindingDefs.Edge("start", "output", "approval", "input"),
            FindingDefs.Edge("start", "output", "beside", "input"),
            FindingDefs.Edge("approval", "received", "yes", "input"),
            FindingDefs.Edge("approval", "timedOut", "late", "input"),
        });

    private NodeDefinition WaitNode(string? deadline, string? type = null)
        => FindingDefs.Node("approval", WaitModule.Id, new[] { deadline is null ? ("noDeadline", (object?)true) : ("deadline", (object?)deadline) }
            .Concat(type is null ? Array.Empty<(string, object?)>() : new[] { ("type", (object?)type) }).ToArray());

    private NodeDefinition Node(string name)
    {
        this.steps[name] = new Step("wait." + name);
        return FindingDefs.Node(name, "wait." + name);
    }

    private (IActorRef Executor, TestProbe Probe) Launch(WorkflowDefinition definition, IExecutionCheckpointSink? sink = null, ExecutionCheckpoint? from = null)
    {
        var services = FindingDefs.Services(this.steps.Values.Cast<IWorkflowModule>().Append(this.wait).Append(new ForEachModule()), s =>
        {
            s.AddSingleton(this.store.ExecutionHistory);
            s.AddSingleton<IExpressionEvaluator>(new JintExpressionEvaluator(NullLogger<JintExpressionEvaluator>.Instance));
            s.AddSingleton(new ExecutorLifecycleOptions
            {
                TerminalGracePeriod = TimeSpan.FromSeconds(5),
                RecordRetryDelay = TimeSpan.FromMilliseconds(50),
                WaitPollInterval = this.poll,
                ParkAhead = this.stay,
            });
        });
        var probe = this.CreateTestProbe();
        var executor = probe.ChildActorOf(WorkflowExecutor.Props(
            this.id, definition, new Dictionary<string, object?>(), services, null, sink, from, null, this.waits(new RunWaits(this.Store, this.id, Owner, this.protector, ExecutionCheckpointCodec.Default))));
        executor.Tell(new StartExecution(this.id));
        return (executor, probe);
    }

    private Task<SignalResult> AnswerAsync(string json)
        => this.Store.SignalAsync(this.id, "approval", this.protector.Protect(Encoding.UTF8.GetBytes(json)), Answerer.ByAddress, DateTimeOffset.UtcNow);

    private async Task<WorkflowStatusResponse> StatusAsync(IActorRef executor)
        => await executor.Ask<WorkflowStatusResponse>(new GetWorkflowStatus(this.id), TimeSpan.FromSeconds(5));

    private Task WaitingAsync(IActorRef executor) => this.AwaitAssertAsync(
        async () => (await this.StatusAsync(executor)).NodeStates["approval"].Should().Be(NodeExecutionState.Waiting), Soon);

    private WorkflowCompleted Completed(TestProbe probe)
    {
        var end = probe.FishForMessage(m => m is WorkflowCompleted or WorkflowFailed, Soon);
        return end.Should().BeOfType<WorkflowCompleted>("{0}", (end as WorkflowFailed)?.Error.Message).Subject;
    }

    private static void ExpectNoEnd(TestProbe probe, TimeSpan time)
    {
        var until = DateTime.UtcNow + time;
        while (until - DateTime.UtcNow is { Ticks: > 0 } left)
        {
            (probe.ReceiveOne(left) is WorkflowCompleted or WorkflowFailed).Should().BeFalse("the wait isn't over");
        }
    }

    private string Failed(TestProbe probe)
        => ((WorkflowFailed)probe.FishForMessage(m => m is WorkflowCompleted or WorkflowFailed, Soon)).Error.Message;

    private sealed class Step(string moduleId) : IWorkflowModule
    {
        private int calls;

        public int Calls => Volatile.Read(ref this.calls);

        public object? Input { get; private set; }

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

        public Task<ModuleResult> ExecuteAsync(ModuleExecutionContext context, CancellationToken cancellationToken = default)
        {
            this.Input = context.Inputs.GetValueOrDefault("input");
            Interlocked.Increment(ref this.calls);
            return Task.FromResult(ModuleResult.Ok(new Dictionary<string, object?> { ["output"] = moduleId }));
        }
    }

    // The real one, counting.
    private sealed class CountingWait : IWorkflowModule
    {
        private readonly WaitModule inner = new();
        private int calls;

        public int Calls => Volatile.Read(ref this.calls);

        public string ModuleId => this.inner.ModuleId;

        public string DisplayName => this.inner.DisplayName;

        public string Category => this.inner.Category;

        public string Description => this.inner.Description;

        public string Icon => this.inner.Icon;

        public Version Version => this.inner.Version;

        public ModuleSchema Schema => this.inner.Schema;

        public Task<ModuleResult> ExecuteAsync(ModuleExecutionContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref this.calls);
            return this.inner.ExecuteAsync(context, cancellationToken);
        }
    }

    private sealed class Sink : IExecutionCheckpointSink
    {
        public volatile ExecutionCheckpoint? Last;

        public Task<bool> SaveAsync(ExecutionCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            this.Last = checkpoint;
            return Task.FromResult(true);
        }
    }

    private sealed class Flaky : IRunWaits
    {
        private IRunWaits? inner;
        private int asked;

        public volatile int Failures;

        public int Asked => Volatile.Read(ref this.asked);

        public Flaky Around(IRunWaits waits)
        {
            this.inner = waits;
            return this;
        }

        public Task<WaitOutcome?> SettleAsync(string nodeId, bool timeOut, WaitStart? start = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref this.asked);
            return Interlocked.Decrement(ref this.Failures) >= 0 ? throw new TimeoutException("away") : this.inner!.SettleAsync(nodeId, timeOut, start, cancellationToken);
        }

        public Task<ParkResult> ParkAsync(ExecutionCheckpoint checkpoint, CancellationToken cancellationToken = default)
            => this.inner!.ParkAsync(checkpoint, cancellationToken);
    }

    private sealed class Broken : IExecutionCheckpointProtector
    {
        public byte[] Protect(byte[] plain) => plain;

        public byte[] Unprotect(byte[] protectedBytes) => throw new System.Security.Cryptography.CryptographicException("no key");
    }
}
