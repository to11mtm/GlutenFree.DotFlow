// <copyright file="ClusterMetricsTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using Akka.Actor;
using FluentAssertions;
using LanguageExt;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Workflow.Api.Execution;
using Workflow.Api.Modules;
using Workflow.Api.Observability;
using Workflow.Api.Webhooks;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Persistence.Abstractions;
using Xunit;

/// <summary>
/// Phase 4.4 — <c>executions_active</c> counts the runs executing on this node. A run submitted on A
/// and executed on B raises B's gauge and leaves A's alone, and nothing leaves a gauge raised.
/// </summary>
[Collection(ClusterCollection.Name)]
public sealed class ClusterMetricsTests : IAsyncLifetime
{
    private static readonly ClusterOptions On = new() { Enabled = true };
    private readonly List<ActorSystem> systems = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await Task.WhenAll(this.systems.Select(s => s.Terminate()));

    [Theory]
    [InlineData("completed")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task ARunSubmittedOnA_ButExecutedOnB_IsCountedOnBOnly_AndLeavesAAtZero(string outcome)
    {
        var a = await this.StartNodeAsync(clustered: true);
        var b = await this.StartNodeAsync(clustered: true);
        var id = await a.SubmitAsync();

        a.Metrics.Snapshot().Should().Be(new WorkflowMetricsSnapshot(0, 0, 0, 0, 0), because: "submitting a run doesn't count it on the node that took the request");

        b.System.EventStream.Publish(new ExecutionStateChanged(id, ExecutionState.Pending, ExecutionState.Running, DateTimeOffset.UtcNow));
        await Wait.UntilAsync(() => b.Metrics.Snapshot().Active == 1, "B to count the run as active");
        b.Metrics.Snapshot().Started.Should().Be(1);
        a.Metrics.Snapshot().Active.Should().Be(0);
        new MetricsActiveExecutionTracker(b.Metrics).HasActiveExecutions.Should().BeTrue(because: "B is executing it, so B's hot reload must wait");
        new MetricsActiveExecutionTracker(a.Metrics).HasActiveExecutions.Should().BeFalse(because: "A runs nothing, so A's hot reload must not wait");

        b.System.EventStream.Publish(outcome switch
        {
            "completed" => new WorkflowCompleted(id, default, TimeSpan.Zero),
            "failed" => new WorkflowFailed(id, new InvalidOperationException("x"), TimeSpan.Zero, Option<HashMap<string, object?>>.None),
            _ => (object)new WorkflowFailed(id, new OperationCanceledException("x"), TimeSpan.Zero, Option<HashMap<string, object?>>.None) { Cancelled = true },
        });
        await Wait.UntilAsync(() => b.Metrics.Snapshot().Active == 0, "B's gauge to come back down");

        var done = b.Metrics.Snapshot();
        (done.Completed, done.Failed, done.Cancelled).Should().Be(outcome switch { "completed" => (1L, 0L, 0L), "failed" => (0L, 1L, 0L), _ => (0L, 0L, 1L) });
        a.Metrics.Snapshot().Should().Be(new WorkflowMetricsSnapshot(0, 0, 0, 0, 0));
        new MetricsActiveExecutionTracker(b.Metrics).HasActiveExecutions.Should().BeFalse();
    }

    [Fact]
    public async Task ARunThatLeavesTheNodeWithoutAnEnd_DropsOutOfTheGauge_WithoutCountingAnOutcome()
    {
        var node = await this.StartNodeAsync(clustered: true);
        var (left, other) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var id in new[] { left, other })
        {
            node.System.EventStream.Publish(new ExecutionStateChanged(id, ExecutionState.Pending, ExecutionState.Running, DateTimeOffset.UtcNow));
        }

        await Wait.UntilAsync(() => node.Metrics.Snapshot().Active == 2, "both runs to count");

        node.System.EventStream.Publish(new ExecutionLeftNode(left));
        await Wait.UntilAsync(() => node.Metrics.Snapshot().Active == 1, "the released run to leave the gauge");

        node.Metrics.Snapshot().Should().Be(new WorkflowMetricsSnapshot(2, 0, 0, 0, 1), because: "no completed, failed or cancelled outcome is counted");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARunThatWaitsAndGoesOn_IsActiveOnlyWhileItExecutes_AndStartedOnce(bool clustered)
    {
        var node = await this.StartNodeAsync(clustered);
        var (id, cancelled) = (clustered ? Guid.NewGuid() : await node.SubmitAsync(), Guid.NewGuid());
        var stream = node.System.EventStream;
        void Change(ExecutionState from, ExecutionState to) => stream.Publish(new ExecutionStateChanged(id, from, to, DateTimeOffset.UtcNow));
        Change(ExecutionState.Pending, ExecutionState.Running);
        Change(ExecutionState.Running, ExecutionState.Waiting);
        stream.Publish(new ExecutionLeftNode(id));
        new ParkedRunCancelled(cancelled, "Cancelled by ann", DateTimeOffset.UtcNow).Publish(stream);
        await Wait.UntilAsync(() => node.Metrics.Snapshot().Cancelled == 1, "the cancelled run to be counted");
        node.Metrics.Snapshot().Should().Be(new WorkflowMetricsSnapshot(1, 0, 0, 1, 0), because: "a parked run executes nowhere, and one that is cancelled isn't another start");

        Change(ExecutionState.Waiting, ExecutionState.Running);
        await Wait.UntilAsync(() => node.Metrics.Snapshot().Active == 1, "the run to go on");
        stream.Publish(new WorkflowCompleted(id, default, TimeSpan.Zero));
        await Wait.UntilAsync(() => node.Metrics.Snapshot().Completed == 1, "the completion");

        node.Metrics.Snapshot().Should().Be(new WorkflowMetricsSnapshot(1, 1, 0, 1, 0));
    }

    [Fact]
    public async Task ALeaveForARunThisNodeNeverCounted_ChangesNothing()
    {
        var node = await this.StartNodeAsync(clustered: true);
        var running = Guid.NewGuid();
        node.System.EventStream.Publish(new ExecutionStateChanged(running, ExecutionState.Pending, ExecutionState.Running, DateTimeOffset.UtcNow));
        await Wait.UntilAsync(() => node.Metrics.Snapshot().Active == 1, "the run to count");

        node.System.EventStream.Publish(new ExecutionLeftNode(Guid.NewGuid()));
        node.System.EventStream.Publish(new ExecutionLeftNode(Guid.NewGuid()));
        var second = Guid.NewGuid();
        node.System.EventStream.Publish(new ExecutionStateChanged(second, ExecutionState.Pending, ExecutionState.Running, DateTimeOffset.UtcNow));
        await Wait.UntilAsync(() => node.Metrics.Snapshot().Started == 2, "the second run to count");

        node.Metrics.Snapshot().Active.Should().Be(2, because: "a stranger's departure must not take another run's place in the gauge");
    }

    [Fact]
    public async Task ARunThatFailsBeforeItStarts_NeverLeavesTheGaugeRaised_AndNeverTakesAnotherRunsPlace()
    {
        var node = await this.StartNodeAsync(clustered: true);
        var (running, rejected) = (Guid.NewGuid(), Guid.NewGuid());

        node.System.EventStream.Publish(new ExecutionStateChanged(running, ExecutionState.Pending, ExecutionState.Running, DateTimeOffset.UtcNow));
        await Wait.UntilAsync(() => node.Metrics.Snapshot().Active == 1, "the first run to count");

        // Port validation fails in the executor before it ever reaches Running: a terminal event, no start~
        node.System.EventStream.Publish(new WorkflowFailed(rejected, new InvalidOperationException("port validation failed"), TimeSpan.Zero, Option<HashMap<string, object?>>.None));
        await Wait.UntilAsync(() => node.Metrics.Snapshot().Failed == 1, "the rejected run to be counted");

        node.Metrics.Snapshot().Active.Should().Be(1, because: "the failed run must not decrement the run that is still going");
        node.Metrics.Snapshot().Started.Should().Be(2);

        node.System.EventStream.Publish(new WorkflowCompleted(running, default, TimeSpan.Zero));
        await Wait.UntilAsync(() => node.Metrics.Snapshot().Active == 0, "the gauge to come down");
    }

    [Fact]
    public async Task ARunTheSupervisorRejects_IsNotCountedAnywhere()
    {
        var a = await this.StartNodeAsync(clustered: true, supervisorRejects: true);

        var result = await a.Service.StartAsync(Guid.NewGuid(), new Dictionary<string, object?>(), new ExecutionStartOptions());

        result.Success.Should().BeFalse();
        a.Metrics.Snapshot().Should().Be(new WorkflowMetricsSnapshot(0, 0, 0, 0, 0));
    }

    [Fact]
    public async Task WithClusteringOff_TheSubmittingNodeCountsTheRun_AsToday()
    {
        var node = await this.StartNodeAsync(clustered: false);
        var id = await node.SubmitAsync();

        node.Metrics.Snapshot().Active.Should().Be(1);
        node.Metrics.Snapshot().Started.Should().Be(1);

        // The state-change event is ignored (no second count), and the terminal event settles the run~
        node.System.EventStream.Publish(new ExecutionStateChanged(id, ExecutionState.Pending, ExecutionState.Running, DateTimeOffset.UtcNow));
        node.System.EventStream.Publish(new WorkflowCompleted(id, default, TimeSpan.Zero));
        await Wait.UntilAsync(() => node.Metrics.Snapshot().Completed == 1, "the completion");

        node.Metrics.Snapshot().Should().Be(new WorkflowMetricsSnapshot(1, 1, 0, 0, 0));
    }

    private async Task<MetricsNode> StartNodeAsync(bool clustered, bool supervisorRejects = false)
    {
        var system = ActorSystem.Create("metrics-" + Guid.NewGuid().ToString("N"));
        this.systems.Add(system);
        var node = new MetricsNode(system, clustered ? On : null, supervisorRejects);
        await node.Recorder.StartAsync(CancellationToken.None);
        return node;
    }

    private sealed class MetricsNode
    {
        public MetricsNode(ActorSystem system, ClusterOptions? cluster, bool supervisorRejects)
        {
            this.System = system;
            this.Metrics = new InMemoryWorkflowMetrics();
            var services = new ServiceCollection().AddSingleton(system).BuildServiceProvider();
            this.Recorder = new ExecutionMetricsRecorder(services, this.Metrics, cluster);

            // Stands in for the supervisor (and, with sharding, wherever the run really executes)~
            var supervisor = system.ActorOf(Props.Create(() => new FakeSupervisor(supervisorRejects)));
            var definitions = new Mock<IWorkflowRepository>();
            definitions
                .Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid id, CancellationToken _) => new WorkflowDefinition(
                    id, "wf", null, new Version(1, 0), Arr<NodeDefinition>.Empty, Arr<ConnectionDefinition>.Empty, HashMap<string, VariableDefinition>.Empty));
            this.Service = new ActorWorkflowExecutionService(
                new WorkflowSupervisorActorRef(supervisor),
                definitions.Object,
                Mock.Of<IExecutionHistoryRepository>(),
                this.Metrics,
                NullLogger<ActorWorkflowExecutionService>.Instance,
                cluster);
        }

        public ActorSystem System { get; }

        public InMemoryWorkflowMetrics Metrics { get; }

        public ExecutionMetricsRecorder Recorder { get; }

        public ActorWorkflowExecutionService Service { get; }

        public async Task<Guid> SubmitAsync()
        {
            var result = await this.Service.StartAsync(Guid.NewGuid(), new Dictionary<string, object?>(), new ExecutionStartOptions());
            result.Success.Should().BeTrue();
            return result.ExecutionId;
        }
    }

    private sealed class FakeSupervisor : ReceiveActor
    {
        public FakeSupervisor(bool rejects)
        {
            this.Receive<CreateWorkflowInstance>(m => this.Sender.Tell(rejects
                ? (IWorkflowMessage)new WorkflowInstanceCreationFailed(m.WorkflowId, new[] { "invalid" })
                : new WorkflowInstanceCreated(Guid.NewGuid(), m.WorkflowId)));
        }
    }
}
