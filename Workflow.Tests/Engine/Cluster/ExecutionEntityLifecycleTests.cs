// <copyright file="ExecutionEntityLifecycleTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using System.Collections.Concurrent;
using Akka.Actor;
using FluentAssertions;
using Workflow.Core.Models;
using Workflow.Engine.Actors;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Persistence.Models;
using Xunit;

/// <summary>Phase 4.4 — what the execution entity does when its executor stops, on a node that is healthy.</summary>
[Collection(ClusterCollection.Name)]
public sealed class ExecutionEntityLifecycleTests : IAsyncLifetime
{
    private ClusterHarness harness = null!;

    public async Task InitializeAsync() => this.harness = await ClusterHarness.CreateAsync();

    public async Task DisposeAsync() => await this.harness.DisposeAsync();

    [Fact]
    public async Task AnExecutorThatThrowsEveryTime_OnAHealthyNode_RunsItsStepOnce_AndEndsFailed()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        n1.ExecutorOverride = start => Props.Create(() => new ThrowingExecutor(start, n1, this.harness));
        var heard = this.Listen(n1);

        // Resumable, with a checkpoint saved before the crash: the case that used to be resumed on every scan.
        var created = await this.harness.StartRunAsync(n1, ClusterHarness.Definition(resumable: true));
        var id = created.ExecutionId;

        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id))?.State == ExecutionState.Failed, 30);
        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(id) is null, 30);
        var record = (await this.harness.History.GetExecutionAsync(id))!;
        record.Error.Should().Contain("executor stopped unexpectedly").And.NotContain(RecoveryPlanner.ReasonPrefix);
        record.CompletedAt.Should().NotBeNull();
        await ClusterHarness.Eventually(() => heard.OfType<WorkflowFailed>().Any(f => f.ExecutionId == id));

        // Several scans (1s each) later: still one start, still one terminal write.
        await Task.Delay(TimeSpan.FromSeconds(4));
        this.harness.Starts.Count(s => s.ExecutionId == id).Should().Be(1);
        n1.History.StatusWrites.Count(w => w.Id == id).Should().Be(1);
    }

    [Fact]
    public async Task AnExecutorThatStopsAfterOwnershipWasLost_WritesNothing_AndPublishesNoTerminalEvent()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var n2 = await this.harness.AddNodeAsync("n2");
        var stopped = new ManualResetEventSlim();

        // The new owner is a live member, or recovery would (rightly) take the row from a dead one.
        n1.ExecutorOverride = start => Props.Create(() => new LoseOwnershipExecutor(start, n1, this.harness, stopped, n2.Owner));
        n2.ExecutorOverride = start => Props.Create(() => new LoseOwnershipExecutor(start, n2, this.harness, stopped, n1.Owner));
        var heard = this.Listen(n1);

        var created = await this.harness.StartRunAsync(n1, ClusterHarness.Definition(resumable: true));
        var id = created.ExecutionId;

        await ClusterHarness.Eventually(() => stopped.IsSet, 30);
        await ClusterHarness.StaysFalse(
            () => n1.History.StatusWrites.Any(w => w.Id == id) || heard.OfType<WorkflowFailed>().Any(f => f.ExecutionId == id),
            TimeSpan.FromSeconds(3),
            "a run someone else owns is not failed by the node that lost it");
        var row = (await this.harness.Ownership.GetAsync(id))!;
        row.Owner.Should().NotBe(this.harness.Executors[id].Node.Owner);
        (await this.harness.History.GetExecutionAsync(id))!.State.Should().Be(ExecutionState.Running);
        heard.OfType<ExecutionLeftNode>().Should().ContainSingle(l => l.ExecutionId == id, because: "this node's gauge drops the run it lost");
    }

    [Fact]
    public async Task ARunThatLeavesTheNodeUnfinished_IsAnnouncedLocally_AndARunThatEndsIsNot()
    {
        var slow = new ExecutionPlacementOptions { ScanInterval = TimeSpan.FromHours(1), DownRemovalMargin = TimeSpan.FromHours(1) };
        var n1 = await this.harness.AddNodeAsync("n1", placement: slow);
        var heard = this.Listen(n1);
        var ended = (await this.harness.StartRunAsync(n1)).ExecutionId;
        var released = (await this.harness.StartRunAsync(n1)).ExecutionId;
        foreach (var id in new[] { ended, released })
        {
            await ClusterHarness.Eventually(() => this.harness.Executors.ContainsKey(id));
            await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id)) is not null);
        }

        this.harness.Executors[ended].Actor.Tell(new FakeExecutor.Complete());
        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(ended) is null, 30);
        var entity = await n1.System.ActorSelection($"/system/sharding/{ExecutionShards.TypeName}/{ExecutionShards.ShardId(released)}/{ExecutionShards.EntityId(released)}")
            .ResolveOne(TimeSpan.FromSeconds(10));
        n1.System.Stop(entity);

        await ClusterHarness.Eventually(() => heard.OfType<ExecutionLeftNode>().Any(l => l.ExecutionId == released), 30);
        await Task.Delay(500);
        heard.OfType<ExecutionLeftNode>().Should().NotContain(l => l.ExecutionId == ended, because: "its terminal event already said so");
    }

    [Fact]
    public async Task IfTheOwnershipCheckThrows_ItIsRetried_AndTheRunStillFailsOnce()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        n1.ExecutorOverride = start => Props.Create(() => new ThrowingExecutor(start, n1, this.harness));
        n1.Ownership.FailSelfClaims = 3;

        var created = await this.harness.StartRunAsync(n1, ClusterHarness.Definition());
        var id = created.ExecutionId;

        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id))?.State == ExecutionState.Failed, 30);
        n1.Ownership.FailSelfClaims.Should().Be(0, because: "the check was retried through every failure");
        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(id) is null, 30);
        n1.History.StatusWrites.Count(w => w.Id == id).Should().Be(1);
        this.harness.Starts.Count(s => s.ExecutionId == id).Should().Be(1);
    }

    [Fact]
    public async Task StatusAndCancelQueries_WhileTheFailureIsBeingWritten_AnswerNotFound_WithoutEndingTheEntity()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        n1.ExecutorOverride = start => Props.Create(() => new ThrowingExecutor(start, n1, this.harness));
        var heard = this.Listen(n1);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        n1.History.UpdateGate = gate;
        var created = await this.harness.StartRunAsync(n1, ClusterHarness.Definition());
        var id = created.ExecutionId;
        await ClusterHarness.Eventually(() => n1.History.Gated > 0, 30, "the failure write is in flight");

        for (var i = 0; i < 3; i++)
        {
            var status = await n1.Region.Ask<Status.Failure>(new GetWorkflowStatus(id), TimeSpan.FromSeconds(10));
            status.Cause.Message.Should().Contain("not found");
            var cancel = await n1.Region.Ask<Status.Failure>(new CancelExecution(id), TimeSpan.FromSeconds(10));
            cancel.Cause.Message.Should().Contain("not found");
        }

        // A passivated entity would release the row and recovery (scanning every second) would start a second failure write.
        await ClusterHarness.StaysFalse(() => n1.History.Gated > 1, TimeSpan.FromSeconds(3), "the failure is written once, by the entity that holds the run");
        gate.SetResult();

        await ClusterHarness.Eventually(() => heard.OfType<WorkflowFailed>().Any(f => f.ExecutionId == id), 30, "the entity survived to publish the failure");
        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(id) is null, 30);
        (await this.harness.History.GetExecutionAsync(id))!.State.Should().Be(ExecutionState.Failed);
        n1.History.StatusWrites.Count(w => w.Id == id).Should().Be(1);
    }

    [Fact]
    public async Task IfTheExecutorCouldNotWriteTheEnd_TheEntityWritesIt_BeforeTheRowGoes_RetryingUntilItWorks()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var created = await this.harness.StartRunAsync(n1);
        var id = created.ExecutionId;
        await ClusterHarness.Eventually(() => this.harness.Executors.ContainsKey(id));
        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id)) is not null);

        // The executor's own write fails, then the entity's first two tries do too.
        n1.History.FailUpdates = 3;
        this.harness.Executors[id].Actor.Tell(new FakeExecutor.Complete());

        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(id) is null, 30);
        var record = (await this.harness.History.GetExecutionAsync(id))!;
        record.State.Should().Be(ExecutionState.Completed, because: "the row must not be removed while history could still say Running");
        record.CompletedAt.Should().NotBeNull();
        n1.History.FailUpdates.Should().Be(0);
        n1.History.StatusWrites.Count(w => w.Id == id).Should().Be(1);
    }

    [Fact]
    public async Task TheEntityWritesTheExecutorsRedactedError_WhenTheExecutorCouldNotWriteIt()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var definition = ClusterHarness.Definition() with
        {
            Variables = LanguageExt.HashMap.create(("token", new VariableDefinition("token", PropertyType.String, null, IsSecret: true))),
        };
        var created = await this.harness.StartRunAsync(n1, definition);
        var id = created.ExecutionId;
        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id)) is not null);
        ExecutionSecrets.Set(id, SecretRedactor.For(definition, new Dictionary<string, object?> { ["token"] = "hunter2hunter2" }));
        n1.History.FailUpdates = 1;

        this.harness.Executors[id].Actor.Tell(new FakeExecutor.Fail("the call with hunter2hunter2 was refused"));

        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(id) is null, 30);
        var record = (await this.harness.History.GetExecutionAsync(id))!;
        record.State.Should().Be(ExecutionState.Failed);
        record.Error.Should().Be($"the call with {SecretRedactor.Mask} was refused");
        record.CompletedAt.Should().NotBeNull();
        ExecutionSecrets.Remove(id);
    }

    [Fact]
    public async Task TheEntityWritesWhoCancelled_WhenTheExecutorCouldNotWriteIt()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var id = (await this.harness.StartRunAsync(n1)).ExecutionId;
        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id)) is not null);
        n1.History.FailUpdates = 1;

        n1.Region.Tell(new CancelExecution(id, "ann"));

        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(id) is null, 30);
        var record = (await this.harness.History.GetExecutionAsync(id))!;
        (record.State, record.Error).Should().Be((ExecutionState.Cancelled, "Cancelled by ann"));
    }

    [Fact]
    public async Task AStatusThatIsAlreadyTerminal_IsNeverOverwritten()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var created = await this.harness.StartRunAsync(n1);
        var id = created.ExecutionId;
        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id)) is not null);

        // The executor says Failed to its parent but history already says Cancelled (someone else's write).
        await this.harness.History.UpdateExecutionStatusAsync(id, ExecutionState.Cancelled, DateTimeOffset.UtcNow, "Cancelled by user");
        n1.History.FailUpdates = 1;
        this.harness.Executors[id].Actor.Tell(new FakeExecutor.Fail("late failure"));

        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(id) is null, 30);
        var record = (await this.harness.History.GetExecutionAsync(id))!;
        record.State.Should().Be(ExecutionState.Cancelled);
        record.Error.Should().Be("Cancelled by user");
    }

    [Fact]
    public async Task WhileTheRowIsBeingRemoved_QueriesAnswerNotFound_WithoutEndingTheEntity()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var created = await this.harness.StartRunAsync(n1);
        var id = created.ExecutionId;
        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id)) is not null);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        n1.Ownership.RemoveGate = gate;

        this.harness.Executors[id].Actor.Tell(new FakeExecutor.Complete());
        await ClusterHarness.Eventually(() => n1.Ownership.RemovesGated >= 1, 30, "the row removal is in flight");

        (await n1.Region.Ask<Status.Failure>(new GetWorkflowStatus(id), TimeSpan.FromSeconds(10))).Cause.Message.Should().Contain("not found");
        (await n1.Region.Ask<Status.Failure>(new CancelExecution(id), TimeSpan.FromSeconds(10))).Cause.Message.Should().Contain("not found");

        // A passivated entity would have released the row (PostStop) while the removal waits.
        await ClusterHarness.StaysFalse(
            () => this.harness.Ownership.GetAsync(id).GetAwaiter().GetResult()?.Owner != n1.Owner,
            TimeSpan.FromSeconds(2),
            "the entity still holds the row while it removes it");
        gate.SetResult();

        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(id) is null, 30);
        (await this.harness.History.GetExecutionAsync(id))!.State.Should().Be(ExecutionState.Completed);
    }

    private ConcurrentQueue<object> Listen(TestNode node)
    {
        var heard = new ConcurrentQueue<object>();
        var collector = node.System.ActorOf(Props.Create(() => new Collector(heard)));
        node.System.EventStream.Subscribe(collector, typeof(WorkflowFailed));
        node.System.EventStream.Subscribe(collector, typeof(ExecutionStateChanged));
        node.System.EventStream.Subscribe(collector, typeof(ExecutionLeftNode));
        return heard;
    }

    private sealed class Collector : ReceiveActor
    {
        public Collector(ConcurrentQueue<object> sink) => this.ReceiveAny(sink.Enqueue);
    }

    /// <summary>Records its start, saves its history and checkpoint like a real run, then crashes the same way every time.</summary>
    private sealed class ThrowingExecutor : ReceiveActor
    {
        public ThrowingExecutor(ExecutorStart start, TestNode node, ClusterHarness harness)
        {
            this.Receive<StartExecution>(_ =>
            {
                harness.Starts.Enqueue(new ExecutorStarted(node.Name, start.ExecutionId, start.ResumeFrom?.Sequence));
                harness.Executors[start.ExecutionId] = (node, this.Self);
                if (start.ResumeFrom is null)
                {
                    node.History.CreateExecutionAsync(new ExecutionRecord(start.ExecutionId, start.Definition.Id, ExecutionState.Running, DateTimeOffset.UtcNow)).GetAwaiter().GetResult();
                    start.CheckpointSink?.SaveAsync(FakeExecutor.Checkpoint(start.ExecutionId, start.Definition, start.Inputs, DateTimeOffset.UtcNow)).GetAwaiter().GetResult();
                }

                // Not an InvalidOperationException: the shared strategy would stop that one anyway.
                throw new NotSupportedException("deterministic crash");
            });
        }
    }

    /// <summary>Hands its row to another owner, then stops without a result, as an executor does that lost ownership.</summary>
    private sealed class LoseOwnershipExecutor : ReceiveActor
    {
        private readonly ManualResetEventSlim stopped;

        public LoseOwnershipExecutor(ExecutorStart start, TestNode node, ClusterHarness harness, ManualResetEventSlim stopped, string newOwner)
        {
            this.stopped = stopped;
            this.Receive<StartExecution>(_ =>
            {
                harness.Starts.Enqueue(new ExecutorStarted(node.Name, start.ExecutionId, null));
                harness.Executors[start.ExecutionId] = (node, this.Self);
                node.History.CreateExecutionAsync(new ExecutionRecord(start.ExecutionId, start.Definition.Id, ExecutionState.Running, DateTimeOffset.UtcNow)).GetAwaiter().GetResult();
                harness.Ownership.TryClaimAsync(start.ExecutionId, node.Owner, newOwner).GetAwaiter().GetResult();
                Context.Stop(this.Self);
            });
        }

        protected override void PostStop()
        {
            this.stopped.Set();
            base.PostStop();
        }
    }
}
