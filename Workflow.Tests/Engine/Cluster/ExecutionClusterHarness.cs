// <copyright file="ExecutionClusterHarness.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using System.Collections.Concurrent;
using Akka.Actor;
using Akka.Configuration;
using LanguageExt;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Core.Abstractions;
using Workflow.Core.Models;
using Workflow.Engine.Actors;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Engine.Models;
using Workflow.Engine.Serialization;
using Workflow.Modules;
using Workflow.Modules.Abstractions;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Sqlite;
using Workflow.Tests.Modules;
using Workflow.Tests.Persistence;

/// <summary>A start (or resume) of an executor on a node.</summary>
/// <param name="Node">The node name.</param>
/// <param name="ExecutionId">The execution.</param>
/// <param name="ResumedFromSequence">The checkpoint sequence it was resumed from, or <c>null</c> for a fresh start.</param>
public sealed record ExecutorStarted(string Node, Guid ExecutionId, long? ResumedFromSequence);

/// <summary>
/// Real in-process multi-node clusters sharing one SQLite file, with a fake executor behind the
/// executor props factory. A node can be "killed": its stores and history start failing, as a dead
/// process's would, and its ActorSystem is terminated without leaving the cluster.
/// </summary>
public sealed class ClusterHarness : IAsyncDisposable
{
    public const string FastCluster = """
        akka.coordinated-shutdown.run-by-actor-system-terminate = off
        akka.cluster.failure-detector.heartbeat-interval = 500ms
        akka.cluster.failure-detector.acceptable-heartbeat-pause = 2s
        akka.cluster.split-brain-resolver.stable-after = 3s
        akka.cluster.down-removal-margin = 1s
        akka.cluster.sharding.retry-interval = 500ms
        akka.cluster.sharding.rebalance-interval = 1s
        akka.cluster.sharding.handoff-timeout = 8s
        """;

    private readonly TestDatabaseFile database = new();
    private readonly SqlitePersistenceProvider provider;

    private ClusterHarness()
    {
        this.provider = new SqlitePersistenceProvider(this.database.ConnectionString);
    }

    public List<TestNode> Nodes { get; } = new();

    public ConcurrentQueue<ExecutorStarted> Starts { get; } = new();

    public ConcurrentDictionary<Guid, (TestNode Node, IActorRef Actor)> Executors { get; } = new();

    public ConcurrentDictionary<string, string[]> Protected { get; } = new();

    public IExecutionOwnershipStore Ownership => this.provider.ExecutionOwnership!;

    public IExecutionHistoryRepository History => this.provider.ExecutionHistory;

    public IRunWaitStore Waits => this.provider.RunWaits!;

    public static async Task<ClusterHarness> CreateAsync()
    {
        var harness = new ClusterHarness();
        await harness.provider.InitializeAsync();
        return harness;
    }

    public static WorkflowDefinition Definition(bool resumable = false)
    {
        var node = new NodeDefinition(
            Id: "node1",
            ModuleId: "test.module",
            Name: "Test Node",
            Properties: HashMap<string, System.Text.Json.JsonElement>.Empty,
            Position: null,
            ErrorHandling: null,
            Timeout: null,
            RetryPolicy: null,
            Metadata: null);
        return new WorkflowDefinition(
            Id: Guid.NewGuid(),
            Name: "Test Workflow",
            Description: "A test workflow",
            Version: new Version(1, 0, 0),
            Nodes: Arr.create(node),
            Connections: Arr<ConnectionDefinition>.Empty,
            Variables: HashMap<string, VariableDefinition>.Empty,
            Trigger: null,
            ErrorHandling: null,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: null,
            Tags: null,
            ResumeOnFailover: resumable);
    }

    public async Task<TestNode> AddNodeAsync(
        string name,
        string extraConfig = "",
        string[]? roles = null,
        ExecutionPlacementOptions? placement = null,
        bool startSharding = true)
    {
        var options = new ClusterOptions { Enabled = true, Hostname = "127.0.0.1", Port = 0, MinimumMembers = 1 };
        if (roles is not null)
        {
            options.Roles.AddRange(roles);
        }

        var first = this.Nodes.All(n => n.Killed);
        if (!first)
        {
            options.SeedNodes.Add(this.Nodes.First(n => !n.Killed).System.AsCluster().SelfAddress.ToString());
        }

        var config = ConfigurationFactory.ParseString(FastCluster + "\n" + extraConfig).WithFallback(ClusterHocon.Build(options));
        var system = ActorSystem.Create(ClusterOptions.SystemName, config);
        var cluster = Akka.Cluster.Cluster.Get(system);
        if (first)
        {
            cluster.Join(cluster.SelfAddress);
        }

        var node = new TestNode(this, name, system);
        node.Placement = placement ?? new ExecutionPlacementOptions
        {
            DownRemovalMargin = TimeSpan.FromSeconds(2),
            ScanInterval = TimeSpan.FromSeconds(1),
            RetryDelay = TimeSpan.FromMilliseconds(100),
            RetryMaxDelay = TimeSpan.FromMilliseconds(400),
        };
        this.Nodes.Add(node);

        await Eventually(() => cluster.State.Members.Any(m => m.UniqueAddress.Equals(cluster.SelfUniqueAddress) && m.Status == Akka.Cluster.MemberStatus.Up));
        if (startSharding)
        {
            node.StartSharding();
        }

        return node;
    }

    public async Task<WorkflowInstanceCreated> StartRunAsync(TestNode via, WorkflowDefinition? definition = null, HashMap<string, object?>? inputs = null)
    {
        definition ??= Definition();
        return await via.Supervisor.Ask<WorkflowInstanceCreated>(
            new CreateWorkflowInstance(definition.Id, definition, inputs ?? HashMap<string, object?>.Empty),
            TimeSpan.FromSeconds(30));
    }

    public TestNode? NodeRunning(Guid executionId)
        => this.Executors.TryGetValue(executionId, out var entry) && !entry.Node.Killed ? entry.Node : null;

    public async ValueTask DisposeAsync()
    {
        await Task.WhenAll(this.Nodes.Where(n => !n.Killed).Select(n => n.System.Terminate()));
        await this.provider.DisposeAsync();
        this.database.Dispose();
    }

    public static async Task Eventually(Func<bool> condition, int seconds = 60, string? because = null)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException("The condition was not met in time. " + because);
            }

            await Task.Delay(50);
        }
    }

    public static async Task Eventually(Func<Task<bool>> condition, int seconds = 60, string? because = null)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (!await condition())
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException("The condition was not met in time. " + because);
            }

            await Task.Delay(50);
        }
    }

    /// <summary>Checks that something does NOT happen: waits, failing as soon as <paramref name="violated"/> holds.</summary>
    public static async Task StaysFalse(Func<bool> violated, TimeSpan duration, string because)
    {
        var until = DateTime.UtcNow + duration;
        while (DateTime.UtcNow < until)
        {
            if (violated())
            {
                throw new InvalidOperationException("Violated: " + because);
            }

            await Task.Delay(50);
        }
    }
}

public static class ClusterTestExtensions
{
    public static Akka.Cluster.Cluster AsCluster(this ActorSystem system) => Akka.Cluster.Cluster.Get(system);
}

/// <summary>One node of the test cluster.</summary>
public sealed class TestNode
{
    private readonly ClusterHarness harness;

    public TestNode(ClusterHarness harness, string name, ActorSystem system)
    {
        this.harness = harness;
        this.Name = name;
        this.System = system;
        this.Ownership = new GuardedOwnershipStore(harness.Ownership, this);
        this.History = new GuardedHistory(harness.History, this);
        this.Waits = new GuardedWaits(harness.Waits, this);
    }

    public string Name { get; }

    public ActorSystem System { get; }

    public bool Killed { get; private set; }

    public ExecutionPlacementOptions Placement { get; set; } = new();

    public GuardedOwnershipStore Ownership { get; }

    public GuardedHistory History { get; }

    public GuardedWaits Waits { get; }

    /// <summary>Gets or sets the options of real executors; with them the node runs workflows for real (set before <see cref="StartSharding"/>).</summary>
    public ExecutorLifecycleOptions? RealExecutors { get; set; }

    public IActorRef Region { get; private set; } = ActorRefs.Nobody;

    public IActorRef Supervisor { get; private set; } = ActorRefs.Nobody;

    public ExecutionPlacementServices Services { get; private set; } = null!;

    public string Owner => ExecutionOwner.For(this.System.AsCluster().SelfUniqueAddress);

    /// <summary>Gets or sets a gate the fake executor waits on, after its terminal state is written, before it stops.</summary>
    public TaskCompletionSource? StopGate { get; set; }

    /// <summary>Gets or sets modules the node's registry knows besides the stub (set before <see cref="StartSharding"/>).</summary>
    public IReadOnlyList<IWorkflowModule> ExtraModules { get; set; } = Array.Empty<IWorkflowModule>();

    /// <summary>Gets or sets a replacement for the executor factory (default: the fake executor).</summary>
    public ExecutorPropsFactory? ExecutorOverride { get; set; }

    public void StartSharding()
    {
        var registry = new InMemoryModuleRegistry(skipValidation: true);
        registry.RegisterModule(new StubModule("test.module"));
        foreach (var module in this.ExtraModules)
        {
            registry.RegisterModule(module);
        }

        var di = new ServiceCollection();
        di.AddSingleton<WorkflowValidator>();
        di.AddSingleton<IModuleRegistry>(registry);
        if (this.RealExecutors is { } real)
        {
            di.AddSingleton(real);
            di.AddSingleton<IExecutionHistoryRepository>(this.History);
            this.ExecutorOverride = start =>
            {
                this.harness.Starts.Enqueue(new ExecutorStarted(this.Name, start.ExecutionId, start.ResumeFrom?.Sequence));
                return ExecutorPropsFactories.Default(start);
            };
        }

        this.Services = new ExecutionPlacementServices
        {
            Ownership = this.Ownership,
            History = this.History,
            RunWaits = this.Waits,
            ServiceProvider = di.BuildServiceProvider(),
            ExecutorProps = start => (this.ExecutorOverride ?? this.FakeExecutor)(start),
            Protector = new ReversingProtector(),
            Codec = this.RealExecutors is null ? FakeCodec.Create() : ExecutionCheckpointCodec.Default,
            Options = this.Placement,
        };
        var handle = ExecutionSharding.Start(this.System, this.Services);
        this.Region = handle.Region;

        di.AddSingleton(handle);
        this.Services = new ExecutionPlacementServices
        {
            Ownership = this.Services.Ownership,
            History = this.Services.History,
            RunWaits = this.Services.RunWaits,
            ServiceProvider = di.BuildServiceProvider(),
            ExecutorProps = this.Services.ExecutorProps,
            Protector = this.Services.Protector,
            Codec = this.Services.Codec,
            Options = this.Services.Options,
            Drain = this.Services.Drain,
        };
        this.Supervisor = this.System.ActorOf(WorkflowSupervisor.Props(this.Services.ServiceProvider), "workflow-supervisor");
    }

    /// <summary>Terminates the actor system without leaving the cluster, and makes this node's store writes fail like a dead process's.</summary>
    public async Task KillAsync()
    {
        this.Killed = true;
        await this.System.Terminate();
    }

    private Props FakeExecutor(ExecutorStart start) => Props.Create(() => new FakeExecutor(start, this, this.harness));
}

public sealed class GuardedOwnershipStore : IExecutionOwnershipStore
{
    private readonly IExecutionOwnershipStore inner;
    private readonly TestNode node;

    public GuardedOwnershipStore(IExecutionOwnershipStore inner, TestNode node)
    {
        this.inner = inner;
        this.node = node;
    }

    public Func<Guid, Exception?>? FailCreate { get; set; }

    /// <summary>Gets or sets a gate every row removal waits on (null = no waiting).</summary>
    public TaskCompletionSource? RemoveGate { get; set; }

    /// <summary>Gets how many removals reached the gate.</summary>
    public int RemovesGated => Volatile.Read(ref this.removesGated);

    /// <summary>Gets or sets how many "is it still mine" claims (owner to the same owner) throw before they work.</summary>
    public int FailSelfClaims { get; set; }

    private int removesGated;

    private void Guard()
    {
        if (this.node.Killed)
        {
            throw new InvalidOperationException($"Node {this.node.Name} is dead.");
        }
    }

    public Task<bool> TryCreateAsync(Guid executionId, Guid workflowId, string owner, bool resumable, CancellationToken ct = default)
    {
        this.Guard();
        if (this.FailCreate?.Invoke(executionId) is { } ex)
        {
            throw ex;
        }

        return this.inner.TryCreateAsync(executionId, workflowId, owner, resumable, ct);
    }

    public Task<bool> TrySaveCheckpointAsync(Guid executionId, string owner, long sequence, byte[] checkpoint, CancellationToken ct = default)
    {
        this.Guard();
        return this.inner.TrySaveCheckpointAsync(executionId, owner, sequence, checkpoint, ct);
    }

    public async Task<bool> TryClaimAsync(Guid executionId, string expectedOwner, string newOwner, CancellationToken ct = default)
    {
        this.Guard();
        if (expectedOwner == newOwner && this.FailSelfClaims > 0)
        {
            this.FailSelfClaims--;
            throw new InvalidOperationException("the store is down");
        }

        var claimed = await this.inner.TryClaimAsync(executionId, expectedOwner, newOwner, ct).ConfigureAwait(false);
        if (newOwner == this.node.Owner && Interlocked.Exchange(ref this.claimReplyGate, null) is { } gate)
        {
            this.ClaimReplyHeld.TrySetResult();
            await gate.Task.ConfigureAwait(false);
        }

        return claimed;
    }

    private TaskCompletionSource? claimReplyGate;

    /// <summary>Gets a source that completes when a claim by this node went through but its reply is being held.</summary>
    public TaskCompletionSource ClaimReplyHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Holds the reply of this node's next claim (the row is already changed) until the gate opens.</summary>
    /// <param name="gate">The gate.</param>
    public void HoldNextClaimReply(TaskCompletionSource gate) => this.claimReplyGate = gate;

    public Task<ExecutionOwnership?> GetAsync(Guid executionId, CancellationToken ct = default)
    {
        this.Guard();
        return this.inner.GetAsync(executionId, ct);
    }

    public Task<IReadOnlyList<ExecutionOwnership>> ListAsync(CancellationToken ct = default)
    {
        this.Guard();
        return this.inner.ListAsync(ct);
    }

    public async Task<bool> TryRemoveAsync(Guid executionId, string owner, CancellationToken ct = default)
    {
        this.Guard();
        if (this.RemoveGate is { } gate)
        {
            Interlocked.Increment(ref this.removesGated);
            await gate.Task.ConfigureAwait(false);
        }

        return await this.inner.TryRemoveAsync(executionId, owner, ct).ConfigureAwait(false);
    }
}

public sealed class GuardedWaits(IRunWaitStore inner, TestNode node) : IRunWaitStore
{
    /// <summary>Gets or sets what happens before a park reaches the store.</summary>
    public Func<Task>? BeforePark { get; set; }

    /// <summary>Gets or sets what happens after a park is in the store and before the caller hears of it.</summary>
    public Func<Task>? AfterPark { get; set; }

    /// <summary>Gets or sets what happens after a wake is in the store and before the caller hears of it.</summary>
    public Func<Task>? AfterWake { get; set; }

    /// <summary>Gets or sets a value indicating whether the scan finds nothing on this node.</summary>
    public bool ScanIsBlind { get; set; }

    public async Task<ParkResult> TryParkAsync(ParkedRun run, CancellationToken ct = default)
    {
        this.Guard();
        await (this.BeforePark?.Invoke() ?? Task.CompletedTask);
        var result = await inner.TryParkAsync(run, ct);
        await (this.AfterPark?.Invoke() ?? Task.CompletedTask);
        return result;
    }

    public Task<bool> AnnounceAsync(Guid executionId, string nodeId, string type, CancellationToken ct = default)
        => inner.AnnounceAsync(executionId, nodeId, type, ct);

    public Task<ApprovalClaim> OpenApprovalAsync(Guid executionId, string nodeId, NewApproval approval, CancellationToken ct = default)
        => inner.OpenApprovalAsync(executionId, nodeId, approval, ct);

    public Task<bool> ReplaceApprovalAsync(ApprovalHolder holder, string type, string reference, Guid by, DateTimeOffset at, CancellationToken ct = default)
        => inner.ReplaceApprovalAsync(holder, type, reference, by, at, ct);

    public Task<ApprovalHolder?> FindApprovalAsync(string type, string reference, CancellationToken ct = default)
        => inner.FindApprovalAsync(type, reference, ct);

    public Task SetReminderAsync(Guid executionId, string nodeId, DateTimeOffset at, byte[] request, CancellationToken ct = default)
        => inner.SetReminderAsync(executionId, nodeId, at, request, ct);

    public Task<IReadOnlyList<Reminder>> TakeRemindersAsync(DateTimeOffset now, TimeSpan lease, int limit, CancellationToken ct = default)
        => inner.TakeRemindersAsync(now, lease, limit, ct);

    public Task EndReminderAsync(Guid executionId, string nodeId, CancellationToken ct = default)
        => inner.EndReminderAsync(executionId, nodeId, ct);

    public Task<byte[]?> GetQuestionAsync(Guid executionId, string nodeId, CancellationToken ct = default) => inner.GetQuestionAsync(executionId, nodeId, ct);

    public Task<string?> GetTypeAsync(Guid executionId, string nodeId, CancellationToken ct = default) => inner.GetTypeAsync(executionId, nodeId, ct);

    public Task<PagedResult<OpenWait>> ListAsync(WaitFilter filter, Pagination pagination, CancellationToken ct = default) => inner.ListAsync(filter, pagination, ct);

    public Task<SignalResult> SignalAsync(Guid executionId, string nodeId, byte[] payload, Answerer by, DateTimeOffset at, bool? approved = null, CancellationToken ct = default)
    {
        this.Guard();
        return inner.SignalAsync(executionId, nodeId, payload, by, at, approved, ct);
    }

    public Task<WaitOutcome?> SettleAsync(Guid executionId, string owner, string nodeId, bool timeOut, DateTimeOffset now, WaitStart? start = null, CancellationToken ct = default)
    {
        this.Guard();
        return inner.SettleAsync(executionId, owner, nodeId, timeOut, now, start, ct);
    }

    public async Task<bool> TryWakeAsync(Guid executionId, string owner, CancellationToken ct = default)
    {
        this.Guard();
        var woken = await inner.TryWakeAsync(executionId, owner, ct);
        await (this.AfterWake?.Invoke() ?? Task.CompletedTask);
        return woken;
    }

    public Task<bool> TryReturnAsync(Guid executionId, string owner, CancellationToken ct = default)
    {
        this.Guard();
        return inner.TryReturnAsync(executionId, owner, ct);
    }

    public async Task<IReadOnlyList<Guid>> FindDueAsync(DateTimeOffset now, int limit, CancellationToken ct = default)
    {
        this.Guard();
        return this.ScanIsBlind ? Array.Empty<Guid>() : await inner.FindDueAsync(now, limit, ct);
    }

    public Task<IReadOnlyList<RunWait>> ListOpenAsync(Guid executionId, CancellationToken ct = default)
    {
        this.Guard();
        return inner.ListOpenAsync(executionId, ct);
    }

    private void Guard()
    {
        if (node.Killed)
        {
            throw new InvalidOperationException($"Node {node.Name} is dead.");
        }
    }
}

public sealed class GuardedHistory : IExecutionHistoryRepository
{
    private readonly IExecutionHistoryRepository inner;
    private readonly TestNode node;

    public GuardedHistory(IExecutionHistoryRepository inner, TestNode node)
    {
        this.inner = inner;
        this.node = node;
    }

    /// <summary>Gets the terminal-state writes that took effect, per execution (across all nodes of the harness's life for this node).</summary>
    public ConcurrentQueue<(Guid Id, ExecutionState State, string? Error)> StatusWrites { get; } = new();

    public int FailUpdates { get; set; }

    /// <summary>Gets or sets a gate every terminal-state write waits on (null = no waiting).</summary>
    public TaskCompletionSource? UpdateGate { get; set; }

    /// <summary>Gets how many writes reached the gate.</summary>
    public int Gated => Volatile.Read(ref this.gated);

    private int gated;

    private void Guard()
    {
        if (this.node.Killed)
        {
            throw new InvalidOperationException($"Node {this.node.Name} is dead.");
        }
    }

    public Task<Guid> CreateExecutionAsync(ExecutionRecord record, CancellationToken ct = default)
    {
        this.Guard();
        return this.inner.CreateExecutionAsync(record, ct);
    }

    public bool SupportsRequestKeys => this.inner.SupportsRequestKeys;

    public Task<ExecutionRecord?> FindByRequestKeyAsync(string caller, string key, CancellationToken ct = default)
    {
        this.Guard();
        return this.inner.FindByRequestKeyAsync(caller, key, ct);
    }

    public Task<bool> AcceptExecutionAsync(ExecutionRecord record, CancellationToken ct = default)
    {
        this.Guard();
        return this.inner.AcceptExecutionAsync(record, ct);
    }

    public Task<bool> BeginExecutionAsync(ExecutionRecord record, CancellationToken ct = default)
    {
        this.Guard();
        return this.inner.BeginExecutionAsync(record, ct);
    }

    public async Task<EndExecutionResult> EndExecutionAsync(
        Guid executionId, ExecutionState state, DateTimeOffset endTime, string? error = null, ExecutionState? onlyFrom = null, IReadOnlyDictionary<string, object?>? outputs = null, CancellationToken ct = default)
    {
        this.Guard();
        if (this.UpdateGate is { } gate)
        {
            Interlocked.Increment(ref this.gated);
            await gate.Task.ConfigureAwait(false);
        }

        if (this.FailUpdates > 0)
        {
            this.FailUpdates--;
            throw new InvalidOperationException("history is down");
        }

        var result = await this.inner.EndExecutionAsync(executionId, state, endTime, error, onlyFrom, outputs, ct).ConfigureAwait(false);
        if (result == EndExecutionResult.Ended)
        {
            this.StatusWrites.Enqueue((executionId, state, error));
        }

        return result;
    }

    public Task<IReadOnlyList<ExecutionRecord>> GetExecutionsInStateAsync(ExecutionState state, DateTimeOffset startedBefore, int limit, CancellationToken ct = default)
    {
        this.Guard();
        return this.inner.GetExecutionsInStateAsync(state, startedBefore, limit, ct);
    }

    public Task<ExecutionRecord?> GetExecutionAsync(Guid executionId, CancellationToken ct = default)
    {
        this.Guard();
        return this.inner.GetExecutionAsync(executionId, ct);
    }

    public Task<PagedResult<ExecutionRecord>> FindExecutionsAsync(Guid? workflowId, ExecutionFilter filter, Pagination pagination, CancellationToken ct = default)
        => this.inner.FindExecutionsAsync(workflowId, filter, pagination, ct);

    public Task RecordNodeExecutionAsync(NodeExecutionRecord nodeRecord, CancellationToken ct = default)
    {
        this.Guard();
        return this.inner.RecordNodeExecutionAsync(nodeRecord, ct);
    }

    public Task<IReadOnlyList<NodeExecutionRecord>> GetNodeExecutionsAsync(Guid executionId, CancellationToken ct = default)
        => this.inner.GetNodeExecutionsAsync(executionId, ct);
}

public sealed class ReversingProtector : IExecutionCheckpointProtector
{
    public byte[] Protect(byte[] plain) => plain.Reverse().ToArray();

    public byte[] Unprotect(byte[] protectedBytes) => protectedBytes.Reverse().ToArray();
}

/// <summary>A checkpoint "serializer" for tests: the checkpoint stays in memory, the bytes are its key.</summary>
public static class FakeCodec
{
    private static readonly ConcurrentDictionary<Guid, ExecutionCheckpoint> Store = new();

    public static ExecutionCheckpointCodec Create() => new(
        cp =>
        {
            var key = Guid.NewGuid();
            Store[key] = cp;
            return key.ToByteArray();
        },
        bytes => Store.TryGetValue(new Guid(bytes), out var cp) ? cp : throw new InvalidDataException("unknown checkpoint"));
}

/// <summary>Stands in for <c>WorkflowExecutor</c>: records where it ran, keeps the history and sends the same state changes to its parent.</summary>
public sealed class FakeExecutor : ReceiveActor
{
    private readonly ExecutorStart start;
    private readonly TestNode node;
    private readonly ClusterHarness harness;
    private readonly DateTimeOffset startedAt = DateTimeOffset.UtcNow;
    private ExecutionState state = ExecutionState.Pending;

    public FakeExecutor(ExecutorStart start, TestNode node, ClusterHarness harness)
    {
        this.start = start;
        this.node = node;
        this.harness = harness;

        this.Receive<StartExecution>(_ => this.OnStart());
        this.Receive<GetWorkflowStatus>(m => this.Sender.Tell(new WorkflowStatusResponse(
            m.ExecutionId, this.state, 0, HashMap<string, NodeExecutionState>.Empty, this.startedAt, Option<DateTimeOffset>.None, Option<string>.None)));
        this.Receive<CancelExecution>(_ => this.Finish(ExecutionState.Cancelled));
        this.Receive<Complete>(_ => this.Finish(ExecutionState.Completed));
        this.Receive<Fail>(m => this.Finish(ExecutionState.Failed, m.Error));
        this.Receive<Written>(_ =>
        {
            Context.Parent.Tell(new ExecutionEndRecorded(this.start.ExecutionId));

            // A real executor outlives its terminal event by a grace period: the gate stands in for it.
            var self = this.Self;
            if (this.node.StopGate is { } gate)
            {
                gate.Task.ContinueWith(_ => self.Tell(new Stop()), TaskScheduler.Default);
            }
            else
            {
                Context.Stop(self);
            }
        });
        this.Receive<Stop>(_ => Context.Stop(this.Self));
        this.Receive<Started>(_ =>
        {
            var old = this.state;
            this.state = ExecutionState.Running;
            var changed = new ExecutionStateChanged(this.start.ExecutionId, old, ExecutionState.Running, DateTimeOffset.UtcNow);
            Context.Parent.Tell(changed);
            Context.System.EventStream.Publish(changed);
        });
    }

    public sealed record Complete;

    /// <summary>Ends the run as Failed with <paramref name="Error"/> (the executor tells its parent first, then writes history).</summary>
    /// <param name="Error">The error text.</param>
    public sealed record Fail(string Error);

    private sealed record Written;

    private sealed record Stop;

    private void OnStart()
    {
        var id = this.start.ExecutionId;
        this.harness.Starts.Enqueue(new ExecutorStarted(this.node.Name, id, this.start.ResumeFrom?.Sequence));
        this.harness.Executors[id] = (this.node, this.Self);
        var self = this.Self;

        Task.Run(async () =>
        {
            if (this.start.ResumeFrom is null)
            {
                await this.node.History.BeginExecutionAsync(new ExecutionRecord(id, this.start.Definition.Id, ExecutionState.Running, this.startedAt, BeginToken: Guid.NewGuid()));
                if (this.start.CheckpointSink is { } sink)
                {
                    await sink.SaveAsync(Checkpoint(id, this.start.Definition, this.start.Inputs, this.startedAt));
                }
            }

            return new Started();
        }).PipeTo(self);
    }

    private void Finish(ExecutionState terminal, string? error = null)
    {
        var id = this.start.ExecutionId;
        var old = this.state;
        this.state = terminal;
        Context.Parent.Tell(new ExecutionStateChanged(id, old, terminal, DateTimeOffset.UtcNow));
        if (error is not null)
        {
            Context.Parent.Tell(new WorkflowFailed(id, new InvalidOperationException(error), TimeSpan.Zero, Option<HashMap<string, object?>>.None));
        }
        else if (terminal == ExecutionState.Cancelled)
        {
            // Like the real executor.
            Context.Parent.Tell(new WorkflowFailed(id, new OperationCanceledException(), TimeSpan.Zero, Option<HashMap<string, object?>>.None) { Cancelled = true });
        }

        Task.Run(async () =>
        {
            try
            {
                await this.node.History.EndExecutionAsync(id, terminal, DateTimeOffset.UtcNow, error);
            }
            catch (Exception)
            {
                // Like the real executor: a history write that fails is logged, and the executor still stops.
            }

            return new Written();
        }).PipeTo(this.Self);
    }

    public static ExecutionCheckpoint Checkpoint(Guid id, WorkflowDefinition definition, IReadOnlyDictionary<string, object?> inputs, DateTimeOffset started) => new()
    {
        ExecutionId = id,
        Sequence = 1,
        Definition = definition,
        Inputs = inputs,
        StartedAt = started,
        Variables = new Dictionary<string, object?>(),
        CompletedNodes = Array.Empty<string>(),
        FailedNodes = Array.Empty<string>(),
        SkippedNodes = Array.Empty<string>(),
        NodeOutputs = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
        InactiveEdges = Array.Empty<int>(),
        ActivatedNodes = Array.Empty<string>(),
        RetryAttempts = new Dictionary<string, int>(),
        StartedNodes = new[] { "node1" },
    };

    private sealed record Started;
}
