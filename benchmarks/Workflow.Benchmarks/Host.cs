namespace Workflow.Benchmarks;

using System.Collections.Concurrent;
using System.Diagnostics;
using Akka.Actor;
using Akka.Configuration;
using LanguageExt;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Workflow.Api.Cluster;
using Workflow.Api.Execution;
using Workflow.Api.Observability;
using Workflow.Api.Webhooks;
using Workflow.Core.Abstractions;
using Workflow.Core.Models;
using Workflow.Engine.Actors;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Engine.Models;
using Workflow.Engine.Services;
using Workflow.Modules;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Binding;
using Workflow.Modules.Builtin;
using Workflow.Modules.Builtin.Flow;
using Workflow.Persistence.Abstractions;

/// <summary>What a host is made of. The defaults are those of the API host, except for the log level.</summary>
internal sealed record HostSettings
{
    /// <summary>0: without clustering.</summary>
    public int ClusterNodes { get; init; }

    /// <summary>The API host leaves Akka's own default, INFO, which goes to the console.</summary>
    public string LogLevel { get; init; } = "ERROR";

    public TimeSpan Grace { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The API host registers the in-memory snapshot store.</summary>
    public bool Snapshots { get; init; } = true;

    public TimeSpan ParkAhead { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// The engine as the API host wires it, in this process: supervisor, executors, stores and, if asked for, cluster nodes.
/// Runs are started through the API's own execution service, or directly at the supervisor when there is no store.
/// </summary>
internal sealed class Host : IAsyncDisposable
{
    private readonly List<ActorSystem> systems = new();
    private readonly List<IActorRef> supervisors = new();
    private readonly List<ActorWorkflowExecutionService> services = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<(long At, string? Error)>> ends = new();
    private readonly Store store;
    private int next;

    private Host(Store store) => this.store = store;

    public TimedHistory? History { get; private set; }

    public TimedOwnership? Ownership { get; private set; }

    public TimedWaits? Waits { get; private set; }

    public IExecutionCheckpointProtector Protector { get; } = new DataProtectionCheckpointProtector(new EphemeralDataProtectionProvider());

    public static async Task<Host> StartAsync(Store store, HostSettings settings)
    {
        var host = new Host(store);
        if (store.Provider is { } provider)
        {
            host.History = new TimedHistory(provider.ExecutionHistory, store.OneWriter);
            host.Ownership = new TimedOwnership(provider.ExecutionOwnership!);
            host.Waits = new TimedWaits(provider.RunWaits!);
        }
        else if (settings.ClusterNodes > 0)
        {
            throw new ArgumentException("A cluster needs a store.");
        }

        for (var i = 0; i < Math.Max(1, settings.ClusterNodes); i++)
        {
            await host.AddNodeAsync(settings);
        }

        return host;
    }

    /// <summary>Saves the workflow, if there is a store. The definition to start is returned.</summary>
    public async Task<WorkflowDefinition> SaveAsync(WorkflowDefinition definition)
    {
        if (this.store.Provider is { } provider)
        {
            await provider.Workflows.CreateAsync(definition);
        }

        return definition;
    }

    /// <summary>Starts a run and waits for its end.</summary>
    public async Task<RunTimes> RunAsync(WorkflowDefinition definition)
    {
        var from = Stopwatch.GetTimestamp();
        var id = await this.StartRunAsync(definition).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        var ended = await this.EndOf(id).ConfigureAwait(false);
        return new RunTimes(id, from, started, ended);
    }

    public async Task<Guid> StartRunAsync(WorkflowDefinition definition)
    {
        var node = (int)((uint)Interlocked.Increment(ref this.next) % (uint)this.supervisors.Count);
        if (this.services.Count == 0)
        {
            var reply = await this.supervisors[node]
                .Ask<WorkflowInstanceCreated>(new CreateWorkflowInstance(definition.Id, definition, HashMap<string, object?>.Empty), TimeSpan.FromSeconds(60))
                .ConfigureAwait(false);
            return reply.ExecutionId;
        }

        var result = await this.services[node].StartAsync(definition.Id, new Dictionary<string, object?>(), new ExecutionStartOptions("bench")).ConfigureAwait(false);
        return result.Success ? result.ExecutionId : throw new InvalidOperationException("Not started: " + string.Join("; ", result.Errors));
    }

    /// <summary>When the run's end was announced. Throws if it failed.</summary>
    public async Task<long> EndOf(Guid id)
    {
        var (at, error) = await this.Source(id).Task.WaitAsync(TimeSpan.FromMinutes(5)).ConfigureAwait(false);
        this.ends.TryRemove(id, out _);
        return error is null ? at : throw new InvalidOperationException($"Run {id} failed: {error}");
    }

    /// <summary>Waits until the ends of these runs are saved, and all node records.</summary>
    public async Task SavedAsync(IEnumerable<Guid> runs)
    {
        if (this.History is null)
        {
            return;
        }

        var until = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 300);
        foreach (var id in runs)
        {
            while (!this.History.Ended.ContainsKey(id))
            {
                if (Stopwatch.GetTimestamp() > until)
                {
                    throw new TimeoutException($"The end of {id} was not saved.");
                }

                await Task.Delay(1).ConfigureAwait(false);
            }
        }

        while (this.History.NodesUnderWay > 0)
        {
            await Task.Delay(1).ConfigureAwait(false);
        }
    }

    /// <summary>An answer to a wait, as the API will give it: stored first, then somebody is told.</summary>
    public async Task AnswerAsync(Guid run, string node, bool tell)
    {
        await this.Waits!.SignalAsync(run, node, this.Protector.Protect("\"yes\""u8.ToArray()), DateTimeOffset.UtcNow).ConfigureAwait(false);
        if (tell)
        {
            this.supervisors[0].Tell(new WaitAnswered(run, node));
        }
    }

    public async ValueTask DisposeAsync()
    {
        // One after the other: leaving a cluster all at once takes longer.
        foreach (var system in this.systems)
        {
            await system.Terminate();
        }
    }

    private TaskCompletionSource<(long At, string? Error)> Source(Guid id)
        => this.ends.GetOrAdd(id, _ => new TaskCompletionSource<(long, string?)>(TaskCreationOptions.RunContinuationsAsynchronously));

    private async Task AddNodeAsync(HostSettings settings)
    {
        var log = ConfigurationFactory.ParseString($"akka.loglevel = {settings.LogLevel}\nakka.stdout-loglevel = {settings.LogLevel}");
        var clustered = settings.ClusterNodes > 0;
        var options = new ClusterOptions { Enabled = clustered, Hostname = "127.0.0.1", Port = 0, MinimumMembers = 1 };
        if (clustered && this.systems.Count > 0)
        {
            options.SeedNodes.Add(Akka.Cluster.Cluster.Get(this.systems[0]).SelfAddress.ToString());
        }

        var system = clustered
            ? ActorSystem.Create(ClusterOptions.SystemName, log.WithFallback(ClusterHocon.Build(options)))
            : ActorSystem.Create(ClusterOptions.SystemName, log);
        this.systems.Add(system);

        var registry = new InMemoryModuleRegistry(skipValidation: true);
        foreach (var module in BuiltinModules.GetAll().Append(new WaitModule()).Append(new PassModule()).Append(new BlobModule()))
        {
            registry.RegisterModule(module, allowOverwrite: true);
        }

        var di = new ServiceCollection();
        di.AddLogging();
        di.AddSingleton<WorkflowValidator>();
        di.AddSingleton<IModuleRegistry>(registry);
        di.AddSingleton<IExpressionEvaluator, JintExpressionEvaluator>();
        di.AddSingleton<IPropertyBinder>(sp => new PropertyBinder(sp.GetService<IExpressionEvaluator>()));
        di.AddSingleton(new ExecutorLifecycleOptions { TerminalGracePeriod = settings.Grace, ParkAhead = settings.ParkAhead });
        if (settings.Snapshots)
        {
            di.AddSingleton<IExecutionStateStore, InMemoryExecutionStateStore>();
        }

        if (this.store.Provider is { } provider)
        {
            di.AddSingleton(provider.Workflows);
            di.AddSingleton<IExecutionHistoryRepository>(this.History!);
            di.AddSingleton(provider.Variables);
            if (!clustered)
            {
                di.AddSingleton(new LocalWaitServices { Waits = this.Waits!, Ownership = this.Ownership!, History = this.History!, Protector = this.Protector });
            }
        }

        var services = di.BuildServiceProvider();
        if (clustered)
        {
            var cluster = Akka.Cluster.Cluster.Get(system);
            if (this.systems.Count == 1)
            {
                cluster.Join(cluster.SelfAddress);
            }

            var until = DateTime.UtcNow.AddSeconds(60);
            while (cluster.SelfMember.Status != Akka.Cluster.MemberStatus.Up)
            {
                if (DateTime.UtcNow > until)
                {
                    throw new TimeoutException("The node did not join the cluster.");
                }

                await Task.Delay(50);
            }

            var handle = ExecutionSharding.Start(system, new ExecutionPlacementServices
            {
                Ownership = this.Ownership!,
                History = this.History!,
                RunWaits = this.Waits,
                ServiceProvider = services,
                ExecutorProps = ExecutorPropsFactories.Default,
                Protector = this.Protector,
                Codec = ExecutionCheckpointCodec.Default,
            });
            di.AddSingleton(handle);
            services = di.BuildServiceProvider();
        }

        var listener = system.ActorOf(Akka.Actor.Props.Create(() => new Listener(this.Source)));
        system.EventStream.Subscribe(listener, typeof(WorkflowCompleted));
        system.EventStream.Subscribe(listener, typeof(WorkflowFailed));

        var supervisor = system.ActorOf(WorkflowSupervisor.Props(services), "workflow-supervisor");
        this.supervisors.Add(supervisor);
        if (this.store.Provider is { } saved)
        {
            this.services.Add(new ActorWorkflowExecutionService(
                new WorkflowSupervisorActorRef(supervisor),
                saved.Workflows,
                this.History!,
                new InMemoryWorkflowMetrics(),
                NullLogger<ActorWorkflowExecutionService>.Instance,
                options));
        }
    }

    private sealed class Listener : ReceiveActor
    {
        public Listener(Func<Guid, TaskCompletionSource<(long, string?)>> source)
        {
            this.Receive<WorkflowCompleted>(m => source(m.ExecutionId).TrySetResult((Stopwatch.GetTimestamp(), null)));
            this.Receive<WorkflowFailed>(m => source(m.ExecutionId).TrySetResult((Stopwatch.GetTimestamp(), m.Error.Message)));
        }
    }
}

/// <summary>Stopwatch timestamps of one run.</summary>
internal sealed record RunTimes(Guid Id, long From, long Started, long Ended)
{
    public double StartMs => Ms(this.From, this.Started);

    public double TotalMs => Ms(this.From, this.Ended);

    public static double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;
}
