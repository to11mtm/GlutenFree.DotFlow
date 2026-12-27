// <copyright file="ClusterDrainTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using Akka.Actor;
using FluentAssertions;
using LanguageExt;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Workflow.Api.Cluster;
using Workflow.Api.Execution;
using Workflow.Api.Webhooks;
using Workflow.Core.Abstractions;
using Workflow.Core.Models;
using Workflow.Engine.Actors;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Engine.Models;
using Workflow.Engine.Services;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Binding;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Tests.Findings;
using Xunit;

/// <summary>Phase 4.4.6 — a node that is stopping drains: no new runs, wait for the ones it has, then leave.</summary>
[Collection(ClusterCollection.Name)]
public sealed class ClusterDrainTests : IAsyncLifetime
{
    private ClusterHarness harness = null!;

    public async Task InitializeAsync() => this.harness = await ClusterHarness.CreateAsync();

    public async Task DisposeAsync() => await this.harness.DisposeAsync();

    [Fact]
    public async Task TheDrain_WaitsForARunningRun_AndItCompletesNormally_WhileStatusKeepsWorking()
    {
        await this.harness.AddNodeAsync("n1");
        var n2 = await this.harness.AddNodeAsync("n2");
        var id = (await this.harness.StartRunAsync(n2)).ExecutionId;
        await this.WaitUntilRunningAsync(id);
        var host = this.harness.Executors[id].Node;

        var drain = ClusterDrain.RunAsync(host.System, host.Services.Drain, TimeSpan.FromSeconds(60));

        await ClusterHarness.StaysFalse(() => drain.IsCompleted, TimeSpan.FromSeconds(1.5), "the run is still going");
        host.Services.Drain.IsDraining.Should().BeTrue();
        (await host.Region.Ask<WorkflowStatusResponse>(new GetWorkflowStatus(id), TimeSpan.FromSeconds(10))).ExecutionId.Should().Be(id);

        this.harness.Executors[id].Actor.Tell(new FakeExecutor.Complete());

        (await drain.WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(DrainOutcome.Drained);
        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id))!.State == ExecutionState.Completed, 30);
        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(id) is null, 30);
        this.harness.Starts.Count(s => s.ExecutionId == id).Should().Be(1, because: "the run was never moved");
    }

    [Fact]
    public async Task ARunThatHasEnded_AndOnlyAwaitsItsGracePeriodAndRowRemoval_DoesNotHoldUpTheDrain()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var id = (await this.harness.StartRunAsync(n1)).ExecutionId;
        await this.WaitUntilRunningAsync(id);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        n1.Ownership.RemoveGate = gate;

        this.harness.Executors[id].Actor.Tell(new FakeExecutor.Complete());
        await ClusterHarness.Eventually(() => n1.Ownership.RemovesGated >= 1, 30, "the ended run is only waiting for its row to go");

        (await ClusterDrain.RunAsync(n1.System, n1.Services.Drain, TimeSpan.FromSeconds(30))).Should().Be(DrainOutcome.Drained);
        gate.SetResult();
    }

    [Fact]
    public async Task ARunThatHasEndedAndIsOnlyInItsGracePeriod_DoesNotHoldUpTheDrain()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var grace = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        n1.StopGate = grace;
        var id = (await this.harness.StartRunAsync(n1)).ExecutionId;
        await this.WaitUntilRunningAsync(id);

        this.harness.Executors[id].Actor.Tell(new FakeExecutor.Complete());
        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id))!.State == ExecutionState.Completed, 30);

        (await ClusterDrain.RunAsync(n1.System, n1.Services.Drain, TimeSpan.FromSeconds(30))).Should().Be(DrainOutcome.Drained);
        (await this.harness.Ownership.GetAsync(id)).Should().NotBeNull(because: "the executor is still in its grace period");
        grace.SetResult();
        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(id) is null, 30);
    }

    [Fact]
    public async Task TheDrain_WaitsUntilTheEndOfTheRunIsInHistory_WithTheRealExecutor()
    {
        // The executor announces the end first and saves it afterwards. A node that left in between would leave a
        // finished run behind as Running, which recovery then fails or runs again.
        var modules = new IWorkflowModule[] { new PassModule("drain.a") };
        var n1 = await this.harness.AddNodeAsync("n1", startSharding: false);
        n1.ExtraModules = modules;
        var provider = this.RealExecutorServices(n1, modules);
        n1.ExecutorOverride = start => ExecutorPropsFactories.Default(start with { ServiceProvider = provider });
        n1.StartSharding();
        var historyIsSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        n1.History.UpdateGate = historyIsSlow;
        var definition = FindingDefs.Definition(new[] { FindingDefs.Node("a", "drain.a") }, System.Array.Empty<ConnectionDefinition>());
        var id = (await this.harness.StartRunAsync(n1, definition)).ExecutionId;
        await ClusterHarness.Eventually(() => n1.History.Gated > 0, 60, "the run has ended and its status is being saved");

        var drain = ClusterDrain.RunAsync(n1.System, n1.Services.Drain, TimeSpan.FromSeconds(60));

        await ClusterHarness.StaysFalse(() => drain.IsCompleted, TimeSpan.FromSeconds(1.5), "the end is not in history yet");
        historyIsSlow.SetResult();
        (await drain.WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(DrainOutcome.Drained);
        (await this.harness.History.GetExecutionAsync(id))!.State.Should().Be(ExecutionState.Completed);
    }

    [Fact]
    public async Task TheDrainStarts_AsSoonAsTheHostBeginsToStop_NotWhenItsTurnComes()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var lifetime = new FakeLifetime();
        var service = new ClusterHostedService(n1.System, n1.Services.Drain, new ClusterOptions { DrainTimeoutSeconds = 5 }, lifetime: lifetime);
        await service.StartAsync(CancellationToken.None);
        n1.Services.Drain.IsDraining.Should().BeFalse();

        lifetime.StopApplication();

        // StopAsync is never called here: the web server may hold the host's stop for as long as a request is open.
        await ClusterHarness.Eventually(() => n1.Services.Drain.IsDraining, 10);
        await ClusterHarness.Eventually(() => n1.System.AsCluster().IsTerminated, 60);
        await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
    }

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => this.stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => this.stopping.Cancel();
    }

    [Fact]
    public async Task TheHostStop_DrainsBeforeItLeavesTheCluster_SoARunningRunCompletesOnItsNode()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var n2 = await this.harness.AddNodeAsync("n2");
        var id = (await this.harness.StartRunAsync(n2)).ExecutionId;
        await this.WaitUntilRunningAsync(id);
        var host = this.harness.Executors[id].Node;
        var service = new ClusterHostedService(host.System, host.Services.Drain, new ClusterOptions { DrainTimeoutSeconds = 60 });

        var stopping = service.StopAsync(CancellationToken.None);

        await ClusterHarness.StaysFalse(
            () => stopping.IsCompleted || host.System.AsCluster().IsTerminated || host.System.AsCluster().SelfMember.Status != Akka.Cluster.MemberStatus.Up,
            TimeSpan.FromSeconds(2),
            "the node stays in the cluster while its run is going");
        host.Services.Drain.IsDraining.Should().BeTrue();

        this.harness.Executors[id].Actor.Tell(new FakeExecutor.Complete());

        await stopping.WaitAsync(TimeSpan.FromSeconds(90));
        (await this.harness.History.GetExecutionAsync(id))!.State.Should().Be(ExecutionState.Completed);
        this.harness.Starts.Count(s => s.ExecutionId == id).Should().Be(1);
        host.System.AsCluster().IsTerminated.Should().BeTrue(because: "after the drain the node left the cluster");
        _ = n1;
    }

    [Fact]
    public async Task ARunLongerThanTheTimeout_IsFailedByAnotherNode_WithTheNodeStoppedReason()
    {
        await this.harness.AddNodeAsync("n1");
        await this.harness.AddNodeAsync("n2");
        var n3 = await this.harness.AddNodeAsync("n3");
        var id = (await this.harness.StartRunAsync(n3)).ExecutionId;
        await this.WaitUntilRunningAsync(id);
        var host = this.harness.Executors[id].Node;

        (await ClusterDrain.RunAsync(host.System, host.Services.Drain, TimeSpan.FromSeconds(2))).Should().Be(DrainOutcome.TimedOut);
        await CoordinatedShutdown.Get(host.System).Run(CoordinatedShutdown.ClrExitReason.Instance);

        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id))?.State == ExecutionState.Failed, 90);
        (await this.harness.History.GetExecutionAsync(id))!.Error.Should().StartWith(RecoveryPlanner.ReasonPrefix);
        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(id) is null, 30);
        this.harness.Starts.Count(s => s.ExecutionId == id).Should().Be(1, because: "a run that is not resumable is failed, not started again");
        this.harness.Nodes.Where(n => n != host).SelectMany(n => n.History.StatusWrites).Count(w => w.Id == id).Should().Be(1);
    }

    [Fact]
    public async Task ARunLongerThanTheTimeout_WithResumeOnFailover_IsResumedByAnotherNode_WithTheRealExecutor_WithoutRepeatingCompletedSteps()
    {
        var a = new PassModule("drain.a");
        var gated = new GatedModule("drain.b");
        var c = new PassModule("drain.c");
        var modules = new IWorkflowModule[] { a, gated, c };
        var nodes = new List<TestNode>();
        foreach (var name in new[] { "n1", "n2", "n3" })
        {
            var node = await this.harness.AddNodeAsync(name, startSharding: false);
            node.ExtraModules = modules;
            var provider = this.RealExecutorServices(node, modules);
            node.ExecutorOverride = start =>
            {
                this.harness.Starts.Enqueue(new ExecutorStarted(node.Name, start.ExecutionId, start.ResumeFrom?.Sequence));
                return ExecutorPropsFactories.Default(start with { ServiceProvider = provider });
            };
            node.StartSharding();
            nodes.Add(node);
        }

        var definition = FindingDefs.Definition(
            new[] { FindingDefs.Node("a", "drain.a"), FindingDefs.Node("b", "drain.b"), FindingDefs.Node("c", "drain.c") },
            new[] { FindingDefs.Edge("a", "output", "b", "input"), FindingDefs.Edge("b", "output", "c", "input") }) with
        {
            ResumeOnFailover = true,
        };
        var id = (await this.harness.StartRunAsync(nodes[2], definition)).ExecutionId;
        await ClusterHarness.Eventually(() => gated.Calls == 1, 60, "step b is running, with a done");
        var host = nodes.Single(n => this.harness.Starts.Any(s => s.ExecutionId == id && s.Node == n.Name));

        (await ClusterDrain.RunAsync(host.System, host.Services.Drain, TimeSpan.FromSeconds(2))).Should().Be(DrainOutcome.TimedOut);
        await CoordinatedShutdown.Get(host.System).Run(CoordinatedShutdown.ClrExitReason.Instance);

        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id))?.State == ExecutionState.Completed, 120);
        var resumed = this.harness.Starts.Single(s => s.ExecutionId == id && s.ResumedFromSequence is not null);
        resumed.Node.Should().NotBe(host.Name);
        (a.Calls, gated.Calls, c.Calls).Should().Be((1, 2, 1), because: "a was done and is not repeated; b was in flight and runs again; c runs once");
        await ClusterHarness.Eventually(async () => await this.harness.Ownership.GetAsync(id) is null, 30);
    }

    [Fact]
    public async Task RunsSubmittedDuringADrain_KeepTheirId_AndStartExactlyOnceElsewhere_OnceTheNodeHasLeft()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var n2 = await this.harness.AddNodeAsync("n2");
        var n3 = await this.harness.AddNodeAsync("n3");
        _ = n1.Services.Drain.BeginDrain();

        var starts = Enumerable.Range(0, 30).Select(i => this.StartAsync(new[] { n2, n3 }[i % 2], TimeSpan.FromSeconds(60))).ToArray();
        await ClusterHarness.Eventually(() => n1.Services.Drain.Postponed > 0, 30, "some of the runs belong to a shard of n1");
        this.harness.Starts.Should().NotContain(s => s.Node == "n1");
        await CoordinatedShutdown.Get(n1.System).Run(CoordinatedShutdown.ClrExitReason.Instance);

        var results = await Task.WhenAll(starts);

        results.Should().OnlyContain(r => r.Success);
        var ids = results.Select(r => r.ExecutionId).ToArray();
        await ClusterHarness.StaysFalse(() => this.harness.Starts.Count > ids.Length, TimeSpan.FromSeconds(2), "no run starts twice");
        this.harness.Starts.Select(s => s.ExecutionId).Should().BeEquivalentTo(ids);
        this.harness.Starts.Should().NotContain(s => s.Node == "n1", because: "n1 is draining");
        (await this.harness.Ownership.ListAsync()).Select(r => r.ExecutionId).Should().BeEquivalentTo(ids);
        (await this.harness.History.GetExecutionsInStateAsync(ExecutionState.Pending, DateTimeOffset.MaxValue, 100))
            .Should().BeEmpty(because: "every run was started under the id it was accepted with");
    }

    [Fact]
    public async Task DrainingTheLastNode_RefusesTheRunForNow_AndItStaysPending()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        _ = n1.Services.Drain.BeginDrain();

        var result = await this.StartAsync(n1, TimeSpan.FromSeconds(3));

        (result.Success, result.Unavailable).Should().Be((false, true));
        n1.Services.Drain.Postponed.Should().BeGreaterThan(1, because: "it was asked again until the time was up");
        this.harness.Starts.Should().BeEmpty();
        (await this.harness.Ownership.ListAsync()).Should().BeEmpty();
        (await this.harness.History.GetExecutionsInStateAsync(ExecutionState.Pending, DateTimeOffset.MaxValue, 100)).Should().ContainSingle();
    }

    [Fact]
    public async Task ADrainingNode_AnswersThatTheSameStartCanBeAskedAgain()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        _ = n1.Services.Drain.BeginDrain();
        var definition = ClusterHarness.Definition();
        var id = Guid.NewGuid();

        var reply = await n1.Region.Ask<StartPostponed>(
            new PlaceExecution(id, new CreateWorkflowInstance(definition.Id, definition, HashMap<string, object?>.Empty)),
            TimeSpan.FromSeconds(15));

        reply.ExecutionId.Should().Be(id);
        this.harness.Starts.Should().BeEmpty();
    }

    [Fact]
    public async Task ARecoveryAskedOfADrainingNode_IsIgnored_AndTheRowStaysForTheNextScan()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var dead = "dead-host:1#1";
        var id = Guid.NewGuid();
        var workflow = Guid.NewGuid();
        (await this.harness.Ownership.TryCreateAsync(id, workflow, dead, resumable: false)).Should().BeTrue();
        await this.harness.History.CreateExecutionAsync(new ExecutionRecord(id, workflow, ExecutionState.Running, DateTimeOffset.UtcNow.AddMinutes(-1)));
        _ = n1.Services.Drain.BeginDrain();
        var entity = n1.System.ActorOf(ExecutionEntity.Props(n1.Services));

        entity.Tell(new RecoverExecution(id, dead));

        await ClusterHarness.StaysFalse(
            () => this.harness.Ownership.GetAsync(id).GetAwaiter().GetResult()?.Owner != dead,
            TimeSpan.FromSeconds(2),
            "a draining node does not take over a run");
        n1.History.StatusWrites.Should().BeEmpty();
    }

    [Fact]
    public async Task ADownedNode_SkipsTheDrain()
    {
        var n1 = await this.harness.AddNodeAsync("n1");
        var n2 = await this.harness.AddNodeAsync("n2");
        n2.Services.Drain.TryEnter().Should().BeTrue("a run is executing there that would hold the drain up");

        n1.System.AsCluster().Down(n2.System.AsCluster().SelfAddress);
        await ClusterHarness.Eventually(() => ClusterDrain.IsOutOfTheCluster(n2.System), 60, "n2 learns it was downed");

        var started = DateTime.UtcNow;
        (await ClusterDrain.RunAsync(n2.System, n2.Services.Drain, TimeSpan.FromSeconds(60))).Should().Be(DrainOutcome.Skipped);
        (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    private async Task<StartResult> StartAsync(TestNode via, TimeSpan limit)
        => (await new RunStarter(new WorkflowSupervisorActorRef(via.Supervisor), via.History, null, clustered: true, NullLogger.Instance, limit)
            .StartAsync(ClusterHarness.Definition(), new Dictionary<string, object?>(), null, null, null, CancellationToken.None))!;

    private async Task WaitUntilRunningAsync(Guid id)
    {
        await ClusterHarness.Eventually(() => this.harness.Executors.ContainsKey(id), 30);
        await ClusterHarness.Eventually(async () => (await this.harness.History.GetExecutionAsync(id)) is not null, 30);
        await ClusterHarness.Eventually(() => this.harness.Executors[id].Node.Services.Drain.Active > 0, 30);
    }

    private IServiceProvider RealExecutorServices(TestNode node, IEnumerable<IWorkflowModule> modules)
        => FindingDefs.Services(modules, s =>
        {
            s.AddSingleton<IExpressionEvaluator>(new JintExpressionEvaluator(NullLogger<JintExpressionEvaluator>.Instance));
            s.AddSingleton<IPropertyBinder>(sp => new PropertyBinder(sp.GetService<IExpressionEvaluator>()));
            s.AddSingleton(new ExecutorLifecycleOptions { TerminalGracePeriod = TimeSpan.Zero });
            s.AddSingleton<IExecutionHistoryRepository>(node.History);
        });

    /// <summary>Its first call blocks until cancelled (the node stops under it); every later call completes at once.</summary>
    private sealed class GatedModule : FindingModuleBase
    {
        public GatedModule(string moduleId)
            : base(moduleId)
        {
        }

        public override ModuleSchema Schema => new(Ports("input"), Ports("output"), Arr<ModulePropertyDefinition>.Empty);

        protected override async Task<ModuleResult> RunAsync(ModuleExecutionContext context, CancellationToken cancellationToken)
        {
            if (this.Calls == 1)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }

            return ModuleResult.Ok(new Dictionary<string, object?> { ["output"] = context.NodeId + "-done" });
        }
    }
}

/// <summary>Phase 4.4.6 — the drain counter on its own.</summary>
public sealed class NodeDrainTests
{
    [Fact]
    public async Task ItIsIdleOnlyOnceItIsDrainingAndTheLastRunHasLeft()
    {
        var drain = new NodeDrain();
        drain.TryEnter().Should().BeTrue();
        drain.TryEnter().Should().BeTrue();

        var idle = drain.BeginDrain();
        drain.Leave();
        idle.IsCompleted.Should().BeFalse(because: "one run is still unfinished");
        drain.Leave();

        await idle.WaitAsync(TimeSpan.FromSeconds(5));
        drain.Active.Should().Be(0);
    }

    [Fact]
    public async Task ADrainWithNothingRunning_IsIdleAtOnce()
    {
        var drain = new NodeDrain();
        drain.WhenIdle.IsCompleted.Should().BeFalse(because: "a node that is not draining is not idle");

        await drain.BeginDrain().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void ADrainingNode_TakesNoNewRun()
    {
        var drain = new NodeDrain();
        _ = drain.BeginDrain();

        drain.TryEnter().Should().BeFalse();
        drain.Active.Should().Be(0);
    }
}

/// <summary>Phase 4.4.6 — the host waits long enough for the drain and the leave that follows it.</summary>
public sealed class ClusterShutdownConfigurationTests
{
    [Theory]
    [InlineData(30, 60)]
    [InlineData(90, 120)]
    [InlineData(0, 30)]
    public void WhenClustered_TheHostShutdownTimeout_CoversTheDrainPlusThirtySeconds(int drainSeconds, int expectedSeconds)
    {
        var options = Build(enabled: true, drainSeconds);

        options.ShutdownTimeout.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Fact]
    public void WhenClusteringIsOff_TheHostShutdownTimeout_IsLeftAlone()
    {
        Build(enabled: false, 30).ShutdownTimeout.Should().Be(new HostOptions().ShutdownTimeout);
    }

    [Fact]
    public void ABiggerConfiguredShutdownTimeout_IsKept()
    {
        var options = Build(enabled: true, 30, configureHost: o => o.ShutdownTimeout = TimeSpan.FromMinutes(10));

        options.ShutdownTimeout.Should().Be(TimeSpan.FromMinutes(10));
    }

    private static HostOptions Build(bool enabled, int drainSeconds, Action<HostOptions>? configureHost = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cluster:Enabled"] = enabled.ToString(),
            ["Cluster:Hostname"] = "node1.example",
            ["Cluster:SeedNodes:0"] = "akka.tcp://dotflow@node1.example:4053",
            ["Cluster:DrainTimeoutSeconds"] = drainSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
        }).Build();
        var services = new ServiceCollection().AddOptions();
        if (configureHost is not null)
        {
            services.Configure(configureHost);
        }

        services.AddDotFlowActorSystem(config);
        return services.BuildServiceProvider().GetRequiredService<IOptions<HostOptions>>().Value;
    }
}
