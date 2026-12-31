// <copyright file="RunStarterTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Api;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.TestKit.Xunit2;
using FluentAssertions;
using LanguageExt;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Workflow.Api.Execution;
using Workflow.Api.Observability;
using Workflow.Api.Webhooks;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Tests.Persistence;
using Xunit;

/// <summary>Plan 13, G3: a run is on record before it is started, and a refused start is an ended run.</summary>
public sealed class RunStarterTests : TestKit
{
    private static readonly WorkflowDefinition Workflow = new(
        Guid.NewGuid(),
        "wf",
        null,
        new Version(1, 0),
        Arr<NodeDefinition>.Empty,
        Arr<ConnectionDefinition>.Empty,
        HashMap<string, VariableDefinition>.Empty.Add("key", new VariableDefinition("key", PropertyType.String, IsSecret: true)))
    { Revision = 7 };

    private readonly InMemoryExecutionHistory history = new();
    private readonly InMemoryWorkflowMetrics metrics = new();
    private ExecutionState? liveState;

    [Fact]
    public async Task TheRunIsOnRecord_BeforeTheEngineIsAsked_UnderTheSameId()
    {
        var seen = new ConcurrentQueue<(Guid? Asked, ExecutionRecord? Known)>();
        var service = this.Service((create, reply) =>
        {
            seen.Enqueue((create.ExecutionId, this.history[create.ExecutionId!.Value]));
            reply(new WorkflowInstanceCreated(create.ExecutionId!.Value, create.WorkflowId));
        });

        var result = await service.StartAsync(Workflow.Id, new Dictionary<string, object?> { ["key"] = "hunter2" }, new ExecutionStartOptions("ann"));

        result.Success.Should().BeTrue();
        var (asked, known) = seen.Single();
        asked.Should().Be(result.ExecutionId);
        (known!.State, known.WorkflowId, known.TriggeredBy, known.WorkflowRevision).Should().Be((ExecutionState.Pending, Workflow.Id, "ann", 7));
        known.Inputs.Should().BeNull();
        this.metrics.Snapshot().Started.Should().Be(1);
    }

    [Fact]
    public async Task AWebhookRun_IsRecordedTheSameWay()
    {
        ExecutionRecord? known = null;
        var launcher = new ActorWorkflowLauncher(
            this.Supervisor((create, reply) =>
            {
                known = this.history[create.ExecutionId!.Value];
                reply(new WorkflowInstanceCreated(create.ExecutionId!.Value, create.WorkflowId));
            }),
            Workflows(),
            NullLogger<ActorWorkflowLauncher>.Instance,
            this.metrics,
            history: this.history);

        var id = await launcher.LaunchAsync(WebhookRegistration.Create("hook", Workflow.Id), new Dictionary<string, object?>());

        (known!.ExecutionId, known.State, known.TriggeredBy).Should().Be((id, ExecutionState.Pending, "webhook:hook"));
        this.metrics.Snapshot().Started.Should().Be(1);
    }

    [Fact]
    public async Task ARunThatCannotBeRecorded_IsNotStarted()
    {
        var asked = 0;
        var broken = new Mock<IExecutionHistoryRepository>();
        broken.Setup(h => h.AcceptExecutionAsync(It.IsAny<ExecutionRecord>(), It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("database is down"));
        var service = this.Service((_, _) => asked++, broken.Object);

        var result = await service.StartAsync(Workflow.Id, new Dictionary<string, object?>(), new ExecutionStartOptions());

        (result.Success, result.Unavailable).Should().Be((false, true));
        result.Errors.Single().Should().NotContain("database is down");
        asked.Should().Be(0);
    }

    [Fact]
    public async Task ARefusedStart_EndsTheRecord_WithTheReason_AndWithoutSecrets()
    {
        var id = Guid.Empty;
        var service = this.Service((create, reply) =>
        {
            id = create.ExecutionId!.Value;
            reply(new Status.Failure(new InvalidOperationException("node n1 can't use 'hunter2'")));
        });

        var result = await service.StartAsync(Workflow.Id, new Dictionary<string, object?> { ["key"] = "hunter2" }, new ExecutionStartOptions());

        (result.Success, result.Unavailable).Should().Be((false, false));
        var record = this.history[id]!;
        record.State.Should().Be(ExecutionState.Failed);
        record.Error.Should().Contain("node n1").And.NotContain("hunter2");
        this.metrics.Snapshot().Started.Should().Be(0);
    }

    [Fact]
    public async Task AnEngineThatAnswersTooLate_DoesNotRunTheRefusedRunAfterAll()
    {
        CreateWorkflowInstance? asked = null;
        var result = (await this.Starter((create, _) => asked = create, TimeSpan.FromMilliseconds(300))
            .StartAsync(Workflow, new Dictionary<string, object?>(), null, null, null, CancellationToken.None))!;

        (result.Success, result.Unavailable).Should().Be((false, true));
        var id = asked!.ExecutionId!.Value;
        this.history[id]!.State.Should().Be(ExecutionState.Failed);
        (await this.history.BeginExecutionAsync(new ExecutionRecord(id, Workflow.Id, ExecutionState.Running, DateTimeOffset.UtcNow, BeginToken: Guid.NewGuid())))
            .Should().BeFalse("the caller was told that it doesn't run");
    }

    [Fact]
    public async Task ARunThatBegan_IsAStartedRun_EvenIfTheEngineDidNotSaySoInTime()
    {
        var id = Guid.Empty;
        var result = (await this.Starter(
                (create, _) =>
                {
                    id = create.ExecutionId!.Value;
                    this.history.BeginExecutionAsync(new ExecutionRecord(id, Workflow.Id, ExecutionState.Running, DateTimeOffset.UtcNow, BeginToken: Guid.NewGuid()));
                },
                TimeSpan.FromMilliseconds(300))
            .StartAsync(Workflow, new Dictionary<string, object?>(), null, null, null, CancellationToken.None))!;

        (result.Success, result.ExecutionId).Should().Be((true, id));
        this.history[id]!.State.Should().Be(ExecutionState.Running);
    }

    [Fact]
    public async Task APostponedStart_IsRepeatedWithTheSameId()
    {
        var asked = new List<Guid>();
        var service = this.Service((create, reply) =>
        {
            asked.Add(create.ExecutionId!.Value);
            reply(asked.Count < 3 ? new StartPostponed(create.ExecutionId.Value) : new WorkflowInstanceCreated(create.ExecutionId.Value, create.WorkflowId));
        });

        var result = await service.StartAsync(Workflow.Id, new Dictionary<string, object?>(), new ExecutionStartOptions());

        result.Success.Should().BeTrue();
        asked.Should().Equal(result.ExecutionId, result.ExecutionId, result.ExecutionId);
    }

    [Fact]
    public async Task AnAcceptedRunThatNobodyHas_CanBeCancelled()
    {
        var id = Guid.NewGuid();
        await this.history.AcceptExecutionAsync(new ExecutionRecord(id, Workflow.Id, ExecutionState.Pending, DateTimeOffset.UtcNow));
        var service = this.Service((_, _) => { });

        (await service.CancelAsync(id, new ChangeContext("ann", true))).Should().BeTrue();

        var record = this.history[id]!;
        (record.State, record.Error).Should().Be((ExecutionState.Cancelled, "Cancelled by ann"));
    }

    [Fact]
    public async Task AParkedRun_CanBeCancelled_WithoutAnExecutor_AndLiveViewersHearOfIt()
    {
        var id = Guid.NewGuid();
        this.history[id] = new ExecutionRecord(id, Workflow.Id, ExecutionState.Waiting, DateTimeOffset.UtcNow);
        var told = new List<ParkedRunCancelled>();
        var supervisor = this.Sys.ActorOf(Props.Create(() => new CancelListener(told)));
        var service = new ActorWorkflowExecutionService(
            new WorkflowSupervisorActorRef(supervisor), Workflows(), this.history, this.metrics, NullLogger<ActorWorkflowExecutionService>.Instance);

        (await service.CancelAsync(id, new ChangeContext("ann", true))).Should().BeTrue();

        (this.history[id]!.State, this.history[id]!.Error).Should().Be((ExecutionState.Cancelled, "Cancelled by ann"));
        await this.AwaitAssertAsync(() => told.Should().ContainSingle().Which.ExecutionId.Should().Be(id));
    }

    private sealed class CancelListener : ReceiveActor
    {
        public CancelListener(List<ParkedRunCancelled> told)
        {
            this.Receive<GetWorkflowStatus>(m => this.Sender.Tell(new Status.Failure(new InvalidOperationException("not found"))));
            this.Receive<ParkedRunCancelled>(told.Add);
        }
    }

    [Fact]
    public async Task AKeyThatTheStoreCannotKeep_IsRefused_AndNothingStarts()
    {
        var asked = 0;
        var nats = new Mock<IExecutionHistoryRepository>(); // SupportsRequestKeys is false
        var service = this.Service((_, _) => asked++, nats.Object);

        var result = await service.StartAsync(Workflow.Id, new Dictionary<string, object?>(), new ExecutionStartOptions(), reference: new StartReference("w", "key"));

        result.Success.Should().BeFalse();
        result.Errors.Single().Should().Contain("SQLite or Postgres");
        asked.Should().Be(0);
        nats.Verify(h => h.AcceptExecutionAsync(It.IsAny<ExecutionRecord>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnEngineThatDoesNotAnswer_LeavesARunWithAKeyPending_AndTheRepeatedRequestStartsIt()
    {
        var inputs = new Dictionary<string, object?>();
        var reference = new StartReference("w", "key");
        var silent = this.Starter((_, _) => { }, TimeSpan.FromMilliseconds(200));

        var first = (await silent.StartAsync(Workflow, inputs, new ExecutionStartOptions(), null, reference.ToRecord(inputs, new ExecutionStartOptions(), null), default))!;

        (first.Success, first.Unavailable).Should().Be((false, true));
        var run = (await this.history.FindByRequestKeyAsync("system", "key"))!;
        run.State.Should().Be(ExecutionState.Pending, "ended, it could never be started with its key");

        var again = await this.Service((create, reply) => reply(new WorkflowInstanceCreated(create.ExecutionId!.Value, create.WorkflowId)))
            .StartAsync(Workflow.Id, inputs, new ExecutionStartOptions(), reference: reference);
        (again.Success, again.Replayed, again.ExecutionId).Should().Be((true, true, run.ExecutionId));
    }

    [Fact]
    public async Task InACluster_AStartWhoseMessageGotLost_IsAskedForAgain_UnderTheSameId()
    {
        var asked = new List<Guid?>();
        var starter = new RunStarter(
            this.Supervisor((create, reply) =>
            {
                asked.Add(create.ExecutionId);
                if (asked.Count == 3)
                {
                    reply(new WorkflowInstanceCreated(create.ExecutionId!.Value, create.WorkflowId));
                }
            }),
            this.history, this.metrics, clustered: true, NullLogger.Instance, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(200));

        var result = (await starter.StartAsync(Workflow, new Dictionary<string, object?>(), null, null, null, default))!;

        result.Success.Should().BeTrue();
        asked.Should().HaveCount(3).And.OnlyContain(id => id == result.ExecutionId);
    }

    [Fact]
    public async Task ARepeatedStart_IsCountedOnce_AndRunsTheRevisionThatWasAccepted()
    {
        var asked = new List<CreateWorkflowInstance>();
        var service = this.Service((create, reply) =>
        {
            asked.Add(create);
            reply(new WorkflowInstanceCreated(create.ExecutionId!.Value, create.WorkflowId, AlreadyStarted: asked.Count > 1));
        });
        Task<StartResult> Start() => service.StartAsync(Workflow.Id, new Dictionary<string, object?>(), new ExecutionStartOptions(), reference: new StartReference("w", "key"));

        var (first, second) = (await Start(), await Start());

        (second.ExecutionId, second.Replayed).Should().Be((first.ExecutionId, true));
        this.metrics.Snapshot().Started.Should().Be(1);
        asked.Select(a => a.Revision).Should().Equal(null, 7);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WaitingForARun_WaitsForItsRecord_ButNotForever(bool recorded)
    {
        // The engine says at once that the run is over; its record follows later, or never.
        this.liveState = ExecutionState.Completed;
        var service = this.Service((create, reply) =>
        {
            var id = create.ExecutionId!.Value;
            reply(new WorkflowInstanceCreated(id, create.WorkflowId));
            if (recorded)
            {
                _ = Task.Delay(1500).ContinueWith(
                    _ => this.history.EndExecutionAsync(id, ExecutionState.Completed, DateTimeOffset.UtcNow, outputs: new Dictionary<string, object?> { ["n.x"] = 1 }),
                    TaskScheduler.Default);
            }
        });

        var (_, final, timedOut) = await service.StartAndWaitAsync(Workflow.Id, new Dictionary<string, object?>(), new ExecutionStartOptions(), TimeSpan.FromSeconds(30));

        (final!.State, final.OutputsSaved, timedOut).Should().Be((ExecutionState.Completed, recorded, false));
        (final.Outputs?.ContainsKey("n.x") ?? false).Should().Be(recorded);
    }

    private static IWorkflowRepository Workflows()
    {
        var workflows = new Mock<IWorkflowRepository>();
        workflows.Setup(w => w.SupportsRevisions).Returns(true);
        workflows.Setup(w => w.GetByIdAsync(Workflow.Id, It.IsAny<CancellationToken>())).ReturnsAsync(Workflow);
        return workflows.Object;
    }

    private RunStarter Starter(Action<CreateWorkflowInstance, Action<object>> onCreate, TimeSpan limit)
        => new(this.Supervisor(onCreate), this.history, this.metrics, clustered: false, NullLogger.Instance, limit);

    private ActorWorkflowExecutionService Service(Action<CreateWorkflowInstance, Action<object>> onCreate, IExecutionHistoryRepository? store = null)
        => new(this.Supervisor(onCreate), Workflows(), store ?? this.history, this.metrics, NullLogger<ActorWorkflowExecutionService>.Instance);

    private WorkflowSupervisorActorRef Supervisor(Action<CreateWorkflowInstance, Action<object>> onCreate)
        => new(this.Sys.ActorOf(Props.Create(() => new FakeSupervisor(onCreate, () => this.liveState))));

    private sealed class FakeSupervisor : ReceiveActor
    {
        public FakeSupervisor(Action<CreateWorkflowInstance, Action<object>> onCreate, Func<ExecutionState?> live)
        {
            this.Receive<CreateWorkflowInstance>(m =>
            {
                var requester = this.Sender;
                onCreate(m, reply => requester.Tell(reply));
            });
            this.Receive<GetWorkflowStatus>(m => this.Sender.Tell(live() is { } state
                ? new WorkflowStatusResponse(m.ExecutionId, state, 100, HashMap<string, NodeExecutionState>.Empty, DateTimeOffset.UtcNow, Option<DateTimeOffset>.None, Option<string>.None)
                : new Status.Failure(new InvalidOperationException($"Execution {m.ExecutionId} not found"))));
        }
    }
}
