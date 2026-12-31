// <copyright file="ExecutionRecoveryTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using System.Collections.Concurrent;
using Akka.Actor;
using FluentAssertions;
using LanguageExt;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Persistence.Models;
using Xunit;

/// <summary>Phase 4.4 — what happens to runs when their node dies, with real clusters and a shared SQLite file.</summary>
[Collection(ClusterCollection.Name)]
public sealed class ExecutionRecoveryTests : IAsyncLifetime
{
    private const string DeadOwner = "dead-host:1#1";
    private ClusterHarness harness = null!;

    public async Task InitializeAsync() => this.harness = await ClusterHarness.CreateAsync();

    public async Task DisposeAsync() => await this.harness.DisposeAsync();

    [Fact]
    public async Task KillingANode_FailsItsRuns_ExactlyOnce_AndLeavesTheOtherRunsAlone()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var n2 = await this.harness.AddNodeAsync("n2");
        var n3 = await this.harness.AddNodeAsync("n3");
        var ids = await this.StartRunsAsync(n1, 15);
        var onDead = ids.Where(id => this.harness.Executors[id].Node == n3).ToArray();
        var elsewhere = ids.Except(onDead).ToArray();
        onDead.Should().NotBeEmpty();
        elsewhere.Should().NotBeEmpty();

        await n3.KillAsync();

        foreach (var id in onDead)
        {
            await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id))?.State == ExecutionState.Failed, 90, "the dead node's runs are failed");
            await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(id) is null, 30);
            var record = (await this.harness.History.GetExecutionAsync(id))!;
            record.Error.Should().StartWith(RecoveryPlanner.ReasonPrefix).And.Contain("not set to resume");
            record.CompletedAt.Should().NotBeNull();
        }

        await Task.Delay(TimeSpan.FromSeconds(5));
        var failedWrites = n1.History.StatusWrites.Concat(n2.History.StatusWrites).Where(w => w.State == ExecutionState.Failed).ToArray();
        foreach (var id in onDead)
        {
            failedWrites.Count(w => w.Id == id).Should().Be(1, because: "a run is failed exactly once");
        }

        foreach (var id in elsewhere)
        {
            failedWrites.Should().NotContain(w => w.Id == id);
            (await this.harness.History.GetExecutionAsync(id))!.State.Should().Be(ExecutionState.Running);
            (await this.harness.Ownership.GetAsync(id))!.Owner.Should().Be(this.harness.Executors[id].Node.Owner);
            this.harness.Starts.Count(s => s.ExecutionId == id).Should().Be(1);
        }
    }

    [Fact]
    public async Task ANodeThatLostTheRun_DoesNotOverwriteWhatTheNewOwnerWrote()
    {
        // A node that was frozen wakes up after its run was taken over, and its executor ends the run in its own way.
        var n1 = await this.harness.AddNodeAsync("n1");
        var id = (await this.harness.StartRunAsync(n1)).ExecutionId;
        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id))?.State == ExecutionState.Running, 30);
        (await this.harness.Ownership.TryClaimAsync(id, n1.Owner, "other-host:1#1")).Should().BeTrue();
        var actor = this.harness.Executors[id].Actor;

        // The fake executor's own write fails, so whatever reaches history comes from the entity.
        n1.History.FailUpdates = 1;
        actor.Tell(new FakeExecutor.Fail("timed out while frozen"));

        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id))!.State == ExecutionState.Failed, 60, "recovery fails the new owner's run in the end");
        (await this.harness.History.GetExecutionAsync(id))!.Error.Should().StartWith(RecoveryPlanner.ReasonPrefix, because: "the old node wrote nothing");
        n1.History.StatusWrites.Should().NotContain(w => w.Error == "timed out while frozen");
    }

    [Fact]
    public async Task ARunThatWasAcceptedButNeverPlaced_IsFailedByTheCoordinator()
    {
        var id = Guid.NewGuid();
        var recent = Guid.NewGuid();
        foreach (var (run, age) in new[] { (id, 6), (recent, 0) })
        {
            await this.harness.History.AcceptExecutionAsync(new ExecutionRecord(run, Guid.NewGuid(), ExecutionState.Pending, DateTimeOffset.UtcNow.AddMinutes(-age)));
        }

        await this.harness.AddNodeAsync("n1", placement: new ExecutionPlacementOptions { PendingScanInterval = TimeSpan.FromMilliseconds(500) });

        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id))!.State == ExecutionState.Failed, 60);
        (await this.harness.History.GetExecutionAsync(id))!.Error.Should().Be(LeftBehindRuns.NeverStarted);
        (await this.harness.History.GetExecutionAsync(recent))!.State.Should().Be(ExecutionState.Pending);
    }

    [Fact]
    public async Task AnEntityStoppedWhileItsClaimIsUnderWay_HandsTheRunBack()
    {
        // The claim went through but nobody is left to hear it: the row would name a live node that doesn't run it.
        var n1 = await this.harness.AddNodeAsync("n1");
        var id = Guid.NewGuid();
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        n1.Ownership.HoldNextClaimReply(reply);
        await this.harness.History.CreateExecutionAsync(new ExecutionRecord(id, Guid.NewGuid(), ExecutionState.Running, DateTimeOffset.UtcNow));
        await this.harness.Ownership.TryCreateAsync(id, Guid.NewGuid(), DeadOwner, resumable: false);
        await n1.Ownership.ClaimReplyHeld.Task.WaitAsync(TimeSpan.FromSeconds(60));

        n1.System.ActorSelection($"/system/sharding/{ExecutionShards.TypeName}/{ExecutionShards.ShardId(id)}/{ExecutionShards.EntityId(id)}").Tell(PoisonPill.Instance);

        // Not before the reply: until then only the claim itself knows whether it went through. Handed back twice, the
        // run could be taken from the next entity on this same node.
        await Task.Delay(300);
        reply.SetResult();
        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id))!.State == ExecutionState.Failed, 30, "the next scan recovers it");
        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(id) is null, 30);
    }

    [Fact]
    public async Task KillingTheOldestNode_StillRecoversItsRuns_ThroughTheMovedSingleton()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var n2 = await this.harness.AddNodeAsync("n2");
        var n3 = await this.harness.AddNodeAsync("n3");
        var ids = await this.StartRunsAsync(n2, 12);
        var onDead = ids.Where(id => this.harness.Executors[id].Node == n1).ToArray();
        onDead.Should().NotBeEmpty();

        await n1.KillAsync();

        foreach (var id in onDead)
        {
            await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id))?.State == ExecutionState.Failed, 120);
        }

        var failedWrites = n2.History.StatusWrites.Concat(n3.History.StatusWrites).Where(w => w.State == ExecutionState.Failed).ToArray();
        onDead.Should().OnlyContain(id => failedWrites.Count(w => w.Id == id) == 1);
    }

    [Fact]
    public async Task ANodeThatIsUnreachableButNotRemoved_HasNothingRecovered()
    {
        // The resolver would take minutes to act: the node stays a member, only unreachable.
        const string never = "akka.cluster.split-brain-resolver.stable-after = 600s";
        var n1 = await this.harness.AddNodeAsync("n1", never);
        var n2 = await this.harness.AddNodeAsync("n2", never);
        var n3 = await this.harness.AddNodeAsync("n3", never);
        var ids = await this.StartRunsAsync(n1, 12);
        var onDead = ids.Where(id => this.harness.Executors[id].Node == n3).ToArray();
        onDead.Should().NotBeEmpty();

        // A second coordinator whose "region" is a probe, to see what recovery would be asked to do. (The real one
        // can't prove this alone: a dead node's runs sit in shards on that same node, which would swallow the request.)
        var asked = new ConcurrentQueue<object>();
        var probe = n1.System.ActorOf(Props.Create(() => new Collector(asked)));
        var strangerRun = await this.OrphanAsync(resumable: false, withHistory: false);
        n1.System.ActorOf(RecoveryCoordinator.Props(n1.Services, probe));

        await n3.KillAsync();
        await ClusterHarness.Eventually(() => n1.System.AsCluster().State.Unreachable.Count == 1, 60);
        await ClusterHarness.Eventually(() => asked.OfType<RecoverExecution>().Any(r => r.ExecutionId == strangerRun), 30, "the probe coordinator is active and finds a real orphan");

        // Well past the down-removal margin (2s) and many scans (1s): nothing may be touched.
        await ClusterHarness.StaysFalse(
            () => n1.History.StatusWrites.Concat(n2.History.StatusWrites).Any(w => w.Id != strangerRun),
            TimeSpan.FromSeconds(10),
            "an unreachable member is not a dead one");
        asked.OfType<RecoverExecution>().Select(r => r.ExecutionId).Should().NotIntersectWith(onDead, because: "n3 is unreachable, not removed");
        foreach (var id in onDead)
        {
            (await this.harness.Ownership.GetAsync(id))!.Owner.Should().Be(n3.Owner);
            (await this.harness.History.GetExecutionAsync(id))!.State.Should().Be(ExecutionState.Running);
        }
    }

    [Fact]
    public async Task RecoveryRacingOnTwoNodes_HasOneWinner()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var n2 = await this.harness.AddNodeAsync("n2");
        var id = await this.OrphanAsync(resumable: false, withHistory: true);
        var a = n1.System.ActorOf(ExecutionEntity.Props(n1.Services));
        var b = n2.System.ActorOf(ExecutionEntity.Props(n2.Services));

        a.Tell(new RecoverExecution(id, DeadOwner));
        b.Tell(new RecoverExecution(id, DeadOwner));

        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id))!.State == ExecutionState.Failed);
        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(id) is null);
        await Task.Delay(1000);
        n1.History.StatusWrites.Concat(n2.History.StatusWrites).Count(w => w.Id == id).Should().Be(1);
    }

    [Fact]
    public async Task AnOrphanWhoseHistoryIsAlreadyTerminal_OnlyLosesItsRow()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var id = await this.OrphanAsync(resumable: true, withHistory: true);
        await this.harness.History.EndExecutionAsync(id, ExecutionState.Completed, DateTimeOffset.UtcNow);

        n1.Region.Tell(new RecoverExecution(id, DeadOwner));

        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(id) is null);
        n1.History.StatusWrites.Should().BeEmpty();
        this.harness.Starts.Should().BeEmpty();
        (await this.harness.History.GetExecutionAsync(id))!.State.Should().Be(ExecutionState.Completed);
    }

    [Fact]
    public async Task AnOrphanWithNoHistoryRecord_GetsOneCreatedAsFailed_AndLiveViewersHearOfIt()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var heard = new ConcurrentQueue<object>();
        var collector = n1.System.ActorOf(Props.Create(() => new Collector(heard)));
        n1.System.EventStream.Subscribe(collector, typeof(WorkflowFailed));
        n1.System.EventStream.Subscribe(collector, typeof(ExecutionStateChanged));
        var id = await this.OrphanAsync(resumable: false, withHistory: false);

        n1.Region.Tell(new RecoverExecution(id, DeadOwner));

        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id))?.State == ExecutionState.Failed);
        var record = (await this.harness.History.GetExecutionAsync(id))!;
        record.Error.Should().StartWith(RecoveryPlanner.ReasonPrefix);
        record.CompletedAt.Should().NotBeNull();
        await ClusterHarness.Eventually(() => heard.OfType<WorkflowFailed>().Any(f => f.ExecutionId == id));
        heard.OfType<ExecutionStateChanged>().Should().Contain(c => c.ExecutionId == id && c.NewState == ExecutionState.Failed);
        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(id) is null);
    }

    [Fact]
    public async Task IfTheFailureCannotBeWrittenToHistory_TheRowIsReleased_AndRetried()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        n1.History.FailUpdates = 1;
        var id = await this.OrphanAsync(resumable: false, withHistory: true);

        n1.Region.Tell(new RecoverExecution(id, DeadOwner));

        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id))!.State == ExecutionState.Failed, 30);
        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(id) is null);
        n1.History.StatusWrites.Count(w => w.Id == id).Should().Be(1);
    }

    [Fact]
    public async Task AResumableRun_IsRestartedWithItsCheckpoint_OnAnotherNode_Once()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var n2 = await this.harness.AddNodeAsync("n2");
        var n3 = await this.harness.AddNodeAsync("n3");
        var created = await this.harness.StartRunAsync(n1, ClusterHarness.Definition(resumable: true));
        var id = created.ExecutionId;
        await ClusterHarness.Eventually(async () => (await this.harness.Ownership.GetAsync(id))?.Sequence == 1, 30, "the first checkpoint is saved");
        var row = (await this.harness.Ownership.GetAsync(id))!;
        row.Resumable.Should().BeTrue();
        var victim = this.harness.Executors[id].Node;

        await victim.KillAsync();

        await ClusterHarness.Eventually(() => this.harness.Starts.Any(s => s.ExecutionId == id && s.ResumedFromSequence == 1), 90);
        var resumed = this.harness.Starts.Single(s => s.ExecutionId == id && s.ResumedFromSequence is not null);
        resumed.Node.Should().NotBe(victim.Name);
        (await this.harness.History.GetExecutionAsync(id))!.State.Should().Be(ExecutionState.Running, because: "a resumed run is not failed");
        var live = new[] { n1, n2, n3 }.First(n => n.Name == resumed.Node);
        (await this.harness.Ownership.GetAsync(id))!.Owner.Should().Be(live.Owner);

        await Task.Delay(3000);
        this.harness.Starts.Count(s => s.ExecutionId == id && s.ResumedFromSequence is not null).Should().Be(1);
        n1.History.StatusWrites.Concat(n2.History.StatusWrites).Concat(n3.History.StatusWrites).Should().NotContain(w => w.Id == id);

        this.harness.Executors[id].Actor.Tell(new FakeExecutor.Complete());
        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(id) is null);
        (await this.harness.History.GetExecutionAsync(id))!.State.Should().Be(ExecutionState.Completed);
    }

    [Fact]
    public async Task AResumableRunWhoseCheckpointCannotBeRead_IsFailedWithThatReason()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var id = await this.OrphanAsync(resumable: true, withHistory: true);
        (await this.harness.Ownership.TrySaveCheckpointAsync(id, DeadOwner, 1, new byte[] { 1, 2, 3 })).Should().BeTrue();

        n1.Region.Tell(new RecoverExecution(id, DeadOwner));

        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id))!.State == ExecutionState.Failed);
        (await this.harness.History.GetExecutionAsync(id))!.Error.Should().Contain("checkpoint could not be read");
        this.harness.Starts.Should().BeEmpty();
    }

    [Fact]
    public async Task AnEntityThatStopsWithAnUnfinishedRun_ReleasesTheRow_AndWritesNoStatus()
    {
        // No scans after the first one: this checks what the entity itself does when it stops.
        var slow = new ExecutionPlacementOptions { ScanInterval = TimeSpan.FromHours(1), DownRemovalMargin = TimeSpan.FromHours(1) };
        var n1 = await this.harness.AddNodeAsync("n1", placement: slow);
        var created = await this.harness.StartRunAsync(n1);
        await ClusterHarness.Eventually(() => this.harness.Executors.ContainsKey(created.ExecutionId));
        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(created.ExecutionId)) is not null);
        var entity = await n1.System.ActorSelection($"/system/sharding/{ExecutionShards.TypeName}/{ExecutionShards.ShardId(created.ExecutionId)}/{ExecutionShards.EntityId(created.ExecutionId)}")
            .ResolveOne(TimeSpan.FromSeconds(10));

        n1.System.Stop(entity);

        await ClusterHarness.Eventually(async () => (await this.harness.Ownership.GetAsync(created.ExecutionId))?.Owner == ExecutionOwner.Released);
        await Task.Delay(500);
        n1.History.StatusWrites.Should().BeEmpty(because: "the entity never writes a terminal status when it stops");
        (await this.harness.History.GetExecutionAsync(created.ExecutionId))!.State.Should().Be(ExecutionState.Running);
    }

    [Fact]
    public async Task AReleasedRow_IsPickedUpByRecovery()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var created = await this.harness.StartRunAsync(n1);
        await ClusterHarness.Eventually(() => this.harness.Executors.ContainsKey(created.ExecutionId));
        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(created.ExecutionId)) is not null);
        var entity = await n1.System.ActorSelection($"/system/sharding/{ExecutionShards.TypeName}/{ExecutionShards.ShardId(created.ExecutionId)}/{ExecutionShards.EntityId(created.ExecutionId)}")
            .ResolveOne(TimeSpan.FromSeconds(10));

        n1.System.Stop(entity);

        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(created.ExecutionId))!.State == ExecutionState.Failed, 30);
        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(created.ExecutionId) is null);
        n1.History.StatusWrites.Count(w => w.Id == created.ExecutionId && w.State == ExecutionState.Failed).Should().Be(1);
    }

    private async Task<List<Guid>> StartRunsAsync(TestNode via, int count)
    {
        var ids = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            ids.Add((await this.harness.StartRunAsync(via)).ExecutionId);
        }

        await ClusterHarness.Eventually(() => ids.All(id => this.harness.Executors.ContainsKey(id)));
        await ClusterHarness.Eventually(async () =>
        {
            foreach (var id in ids)
            {
                if (await this.harness.History.GetExecutionAsync(id) is null)
                {
                    return false;
                }
            }

            return true;
        });
        return ids;
    }

    /// <summary>A row whose owner died, as the dead process left it.</summary>
    private async Task<Guid> OrphanAsync(bool resumable, bool withHistory)
    {
        var id = Guid.NewGuid();
        var workflow = Guid.NewGuid();
        (await this.harness.Ownership.TryCreateAsync(id, workflow, DeadOwner, resumable)).Should().BeTrue();
        if (withHistory)
        {
            await this.harness.History.CreateExecutionAsync(new ExecutionRecord(id, workflow, ExecutionState.Running, DateTimeOffset.UtcNow.AddMinutes(-1)));
        }

        return id;
    }

    private sealed class Collector : ReceiveActor
    {
        public Collector(ConcurrentQueue<object> sink) => this.ReceiveAny(sink.Enqueue);
    }
}
