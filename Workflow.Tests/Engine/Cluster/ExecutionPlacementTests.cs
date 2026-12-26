// <copyright file="ExecutionPlacementTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using Akka.Actor;
using FluentAssertions;
using LanguageExt;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Xunit;

/// <summary>Phase 4.4 — runs are placed on, and found through, the shard region of a real multi-node cluster.</summary>
[Collection(ClusterCollection.Name)]
public sealed class ExecutionPlacementTests : IAsyncLifetime
{
    private ClusterHarness harness = null!;

    public async Task InitializeAsync() => this.harness = await ClusterHarness.CreateAsync();

    public async Task DisposeAsync() => await this.harness.DisposeAsync();

    [Fact]
    public async Task RunsStartedThroughOneNode_ExecuteOnMoreThanOneNode_EachExactlyOnce()
    {
        var nodes = new[] { await this.harness.AddNodeAsync("n1"), await this.harness.AddNodeAsync("n2"), await this.harness.AddNodeAsync("n3") };

        var ids = new List<Guid>();
        for (var i = 0; i < 24; i++)
        {
            ids.Add((await this.harness.StartRunAsync(nodes[0])).ExecutionId);
        }

        await ClusterHarness.Eventually(() => ids.All(id => this.harness.Starts.Any(s => s.ExecutionId == id)));
        await Task.Delay(500);

        var starts = this.harness.Starts.ToArray();
        starts.Select(s => s.Node).Distinct().Should().HaveCountGreaterThan(1, because: "runs are spread over the workers");
        foreach (var id in ids)
        {
            starts.Count(s => s.ExecutionId == id).Should().Be(1, because: "each run executes exactly once");
        }

        (await this.harness.Ownership.ListAsync()).Select(r => r.ExecutionId).Should().BeEquivalentTo(ids);
        (await this.harness.Ownership.ListAsync()).Should().OnlyContain(r => nodes.Any(n => n.Owner == r.Owner));
    }

    [Fact]
    public async Task StatusAndCancel_WorkThroughANodeThatDoesNotOwnTheRun()
    {
        var nodes = new[] { await this.harness.AddNodeAsync("n1"), await this.harness.AddNodeAsync("n2"), await this.harness.AddNodeAsync("n3") };
        var created = await this.harness.StartRunAsync(nodes[0]);
        await ClusterHarness.Eventually(() => this.harness.Starts.Any(s => s.ExecutionId == created.ExecutionId));
        var owner = this.harness.Executors[created.ExecutionId].Node;
        var other = nodes.First(n => n != owner);

        var status = await ClusterHarness_StatusAsync(other, created.ExecutionId);
        status.ExecutionId.Should().Be(created.ExecutionId);
        await ClusterHarness.Eventually(async () => (await ClusterHarness_StatusAsync(other, created.ExecutionId)).State == ExecutionState.Running);

        other.Supervisor.Tell(new CancelExecution(created.ExecutionId));

        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(created.ExecutionId))?.State == ExecutionState.Cancelled);
        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(created.ExecutionId) is null, because: "the row of a finished run is removed");
    }

    [Fact]
    public async Task StatusOfAnUnknownExecution_IsTheSameNotFoundAsTheSupervisorGives()
    {
        var node = await this.harness.AddNodeAsync("n1");

        var reply = await node.Supervisor.Ask<Status.Failure>(new GetWorkflowStatus(Guid.NewGuid()), TimeSpan.FromSeconds(20));

        reply.Cause.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain("not found");
    }

    [Fact]
    public async Task ARunThatCompletes_LeavesNoRow_AndItsEntityPassivates()
    {
        // No recovery scans after the first: the entity itself must remove the row, not recovery clean up after it.
        var slow = new ExecutionPlacementOptions { ScanInterval = TimeSpan.FromHours(1), DownRemovalMargin = TimeSpan.FromHours(1) };
        var node = await this.harness.AddNodeAsync("n1", placement: slow);
        var created = await this.harness.StartRunAsync(node);
        await ClusterHarness.Eventually(() => this.harness.Executors.ContainsKey(created.ExecutionId));
        await ClusterHarness.Eventually(async () => (await this.harness.Ownership.GetAsync(created.ExecutionId)) is not null);
        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(created.ExecutionId)) is not null, because: "the fake executor doesn't wait for its begin");

        this.harness.Executors[created.ExecutionId].Actor.Tell(new FakeExecutor.Complete());

        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(created.ExecutionId) is null);
        (await this.harness.History.GetExecutionAsync(created.ExecutionId))!.State.Should().Be(ExecutionState.Completed);
        var reply = await node.Supervisor.Ask<Status.Failure>(new GetWorkflowStatus(created.ExecutionId), TimeSpan.FromSeconds(10));
        reply.Cause.Message.Should().Contain("not found", because: "after the run the API falls back to history");
    }

    [Fact]
    public async Task ARunAskedForManyTimes_ThroughEveryNode_StartsOnce_AndEveryAnswerIsThatRun()
    {
        var nodes = new[] { await this.harness.AddNodeAsync("n1"), await this.harness.AddNodeAsync("n2") };
        var definition = ClusterHarness.Definition();
        var create = new CreateWorkflowInstance(definition.Id, definition, HashMap<string, object?>.Empty, ExecutionId: Guid.NewGuid());

        var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => nodes[i % 2].Supervisor.Ask<object>(create, TimeSpan.FromSeconds(30))));

        answers.Should().AllBeOfType<WorkflowInstanceCreated>().And.OnlyContain(a => ((WorkflowInstanceCreated)a).ExecutionId == create.ExecutionId);
        answers.Count(a => !((WorkflowInstanceCreated)a).AlreadyStarted).Should().Be(1);
        this.harness.Starts.Should().ContainSingle();
    }

    [Fact]
    public async Task ARunIsNotPassivatedWhileItIsRunning()
    {
        var node = await this.harness.AddNodeAsync("n1");
        var created = await this.harness.StartRunAsync(node);
        await ClusterHarness.Eventually(() => this.harness.Executors.ContainsKey(created.ExecutionId));

        node.System.Settings.Config.GetString("akka.cluster.sharding.passivate-idle-entity-after").Should().Be("off");
        await Task.Delay(3000);

        var status = await node.Supervisor.Ask<WorkflowStatusResponse>(new GetWorkflowStatus(created.ExecutionId), TimeSpan.FromSeconds(10));
        status.State.Should().Be(ExecutionState.Running);
        this.harness.Starts.Count(s => s.ExecutionId == created.ExecutionId).Should().Be(1);
    }

    [Fact]
    public async Task ADuplicateCreate_StartsNothing_AndLeavesTheOriginalRunAlone()
    {
        var node = await this.harness.AddNodeAsync("n1");
        var created = await this.harness.StartRunAsync(node);
        await ClusterHarness.Eventually(() => this.harness.Executors.ContainsKey(created.ExecutionId));
        var definition = ClusterHarness.Definition();

        var reply = await node.Region.Ask<WorkflowInstanceCreated>(
            new PlaceExecution(created.ExecutionId, new CreateWorkflowInstance(definition.Id, definition, HashMap<string, object?>.Empty)),
            TimeSpan.FromSeconds(10));

        reply.Should().Be(new WorkflowInstanceCreated(created.ExecutionId, definition.Id, AlreadyStarted: true));
        await Task.Delay(500);
        this.harness.Starts.Count(s => s.ExecutionId == created.ExecutionId).Should().Be(1);
        (await node.Supervisor.Ask<WorkflowStatusResponse>(new GetWorkflowStatus(created.ExecutionId), TimeSpan.FromSeconds(10))).State.Should().Be(ExecutionState.Running);
    }

    [Fact]
    public async Task ADuplicateCreate_ForAnExistingRowWithNoRun_StartsNothing()
    {
        var node = await this.harness.AddNodeAsync("n1");
        var id = Guid.NewGuid();
        var definition = ClusterHarness.Definition();
        (await this.harness.Ownership.TryCreateAsync(id, definition.Id, "someone:1#1", false)).Should().BeTrue();

        var reply = await node.Region.Ask<WorkflowInstanceCreated>(
            new PlaceExecution(id, new CreateWorkflowInstance(definition.Id, definition, HashMap<string, object?>.Empty)),
            TimeSpan.FromSeconds(20));

        reply.Should().Be(new WorkflowInstanceCreated(id, definition.Id, AlreadyStarted: true));
        this.harness.Starts.Should().BeEmpty();
        (await this.harness.Ownership.GetAsync(id))!.Owner.Should().Be("someone:1#1", because: "the existing row is not touched");
    }

    [Fact]
    public async Task AStoreFailureAtCreate_RepliesFailure_AndStartsNothing()
    {
        var node = await this.harness.AddNodeAsync("n1");
        node.Ownership.FailCreate = _ => new TimeoutException("database unavailable");
        var definition = ClusterHarness.Definition();

        var reply = await node.Supervisor.Ask<Status.Failure>(
            new CreateWorkflowInstance(definition.Id, definition, HashMap<string, object?>.Empty),
            TimeSpan.FromSeconds(20));

        reply.Cause.Should().BeOfType<TimeoutException>();
        await Task.Delay(500);
        this.harness.Starts.Should().BeEmpty();
        (await this.harness.Ownership.ListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task AnInputThatCannotCrossNodes_IsRefusedAtTheSender_WithTheReason()
    {
        var node = await this.harness.AddNodeAsync("n1");
        var definition = ClusterHarness.Definition();

        var reply = await node.Supervisor.Ask<Status.Failure>(
            new CreateWorkflowInstance(definition.Id, definition, HashMap<string, object?>.Empty.Add("bad", new object())),
            TimeSpan.FromSeconds(10));

        reply.Cause.Message.Should().Contain("bad");
        (await this.harness.Ownership.ListAsync()).Should().BeEmpty();
    }

    private static async Task<WorkflowStatusResponse> ClusterHarness_StatusAsync(TestNode via, Guid id)
        => await via.Supervisor.Ask<WorkflowStatusResponse>(new GetWorkflowStatus(id), TimeSpan.FromSeconds(20));
}
