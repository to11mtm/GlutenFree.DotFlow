// <copyright file="ExecutionEventBridge.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.RealTime;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Tools.PublishSubscribe;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Workflow.Api.Contracts.RealTime;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Persistence.Abstractions;

/// <summary>
/// 📡 Phase 3.2 — Bridges the engine's Akka <c>EventStream</c> lifecycle events to SignalR group
/// broadcasts. Runs as an <see cref="IHostedService"/> in the API so <b>Workflow.Engine gains no
/// ASP.NET/SignalR dependency</b> (D2). Events are queued through a channel and processed off the
/// actor thread so a slow client never blocks the engine~ ✨.
/// </summary>
/// <remarks>
/// Phase 4.4 — with clustering on, the node that raised an event also sends the finished client
/// event (<see cref="RealTimeEventEnvelope"/>) to every other node through Akka DistributedPubSub,
/// and those nodes only deliver it to their own clients. Nodes never republish what they receive.
/// </remarks>
public sealed class ExecutionEventBridge : IHostedService
{
    /// <summary>The name of the actor that receives events from other nodes (it must be a child of <c>/user</c>).</summary>
    internal const string ReceiverName = "realtime-event-receiver";

    private static readonly TimeSpan IdleTtl = TimeSpan.FromHours(1);
    private static readonly TimeSpan FinishedGrace = TimeSpan.FromSeconds(30);

    private readonly IServiceProvider services;
    private readonly IHubContext<WorkflowHub, IWorkflowHubClient> hub;
    private readonly ILogger<ExecutionEventBridge> logger;
    private readonly ClusterOptions? cluster;
    private readonly TimeProvider time;
    private readonly Channel<object> channel;
    private readonly ConcurrentDictionary<Guid, WorkflowIdEntry> executionToWorkflow = new();
    private readonly CancellationTokenSource cts = new();

    private ActorSystem? system;
    private IActorRef? forwarder;
    private IActorRef? receiver;
    private IActorRef? mediator;
    private Task? consumer;
    private int stopped;
    private long published;

    /// <summary>Initializes a new instance of the <see cref="ExecutionEventBridge"/> class~ 📡.</summary>
    /// <param name="services">The root service provider.</param>
    /// <param name="hub">The typed hub context for broadcasting.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="cluster">The cluster options; with clustering enabled events are shared across nodes.</param>
    /// <param name="time">The clock (cache expiry only); defaults to the system clock.</param>
    public ExecutionEventBridge(
        IServiceProvider services,
        IHubContext<WorkflowHub, IWorkflowHubClient> hub,
        ILogger<ExecutionEventBridge> logger,
        ClusterOptions? cluster = null,
        TimeProvider? time = null)
    {
        this.services = services;
        this.hub = hub;
        this.logger = logger;
        this.cluster = cluster is { Enabled: true } ? cluster : null;
        this.time = time ?? TimeProvider.System;
        this.channel = System.Threading.Channels.Channel.CreateUnbounded<object>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    }

    /// <summary>Gets how many events this node has published to the other nodes.</summary>
    internal long PublishedCount => Interlocked.Read(ref this.published);

    /// <summary>Gets how many executions currently have a cached workflow id.</summary>
    internal int CachedExecutionCount => this.executionToWorkflow.Count;

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        this.system = this.services.GetRequiredService<ActorSystem>();
        this.forwarder = this.system.ActorOf(
            Props.Create(() => new EventForwarder(this.channel.Writer)), "realtime-event-forwarder");

        foreach (var type in SubscribedTypes)
        {
            this.system.EventStream.Subscribe(this.forwarder, type);
        }

        if (this.cluster is not null)
        {
            this.mediator = DistributedPubSub.Get(this.system).Mediator;
            this.receiver = this.system.ActorOf(
                Props.Create(() => new RemoteEventReceiver(this.channel.Writer, this.mediator)), ReceiverName);
        }

        this.consumer = Task.Run(() => this.ConsumeAsync(this.cts.Token));
        this.logger.LogInformation("📡 Real-time execution event bridge started~");
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Idempotent: the host (and WebApplicationFactory disposal) may call StopAsync more than once~
        if (Interlocked.Exchange(ref this.stopped, 1) == 1)
        {
            return;
        }

        if (this.system is not null && this.forwarder is not null)
        {
            foreach (var type in SubscribedTypes)
            {
                this.system.EventStream.Unsubscribe(this.forwarder, type);
            }

            this.system.Stop(this.forwarder);
        }

        if (this.system is not null && this.receiver is not null)
        {
            this.system.Stop(this.receiver);
        }

        this.channel.Writer.TryComplete();

        try
        {
            if (!this.cts.IsCancellationRequested)
            {
                this.cts.Cancel();
            }
        }
        catch (ObjectDisposedException)
        {
            // Already disposed — nothing to cancel~
        }

        if (this.consumer is not null)
        {
            try
            {
                await this.consumer.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown~
            }
        }

        this.cts.Dispose();
        this.logger.LogInformation("📡 Real-time execution event bridge stopped~");
    }

    private static readonly Type[] SubscribedTypes =
    {
        typeof(ExecutionStateChanged),
        typeof(NodeStateChanged),
        typeof(ProgressUpdate),
        typeof(WorkflowCompleted),
        typeof(WorkflowFailed),
        typeof(NodeExecutionCompleted),
        typeof(NodeExecutionFailed),
        typeof(StreamRegionProgress),
    };

    private async Task ConsumeAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var message in this.channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    if (message is RealTimeEventEnvelope envelope)
                    {
                        await this.DeliverRemoteAsync(envelope).ConfigureAwait(false);
                    }
                    else
                    {
                        await this.DispatchAsync(message, ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    // A broadcast failure (e.g. a dropped client) must never break the bridge~
                    this.logger.LogWarning(ex, "📡 Failed to broadcast a real-time event~");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown~
        }
    }

    private async Task DispatchAsync(object message, CancellationToken ct)
    {
        // Non-start state transitions map to nothing (terminal states arrive via Workflow*/NodeExecution* events)~
        if (RealTimeClientEvent.From(message, this.time.GetUtcNow()) is not { } mapped)
        {
            return;
        }

        var evt = mapped.WithWorkflow(await this.ResolveWorkflowIdAsync(mapped.ExecutionId, ct).ConfigureAwait(false));

        // The error text is already redacted: the executor publishes it through ExecutionSecrets.Error
        // before it reaches the EventStream, and the other nodes know no secrets of this run~ 🔒
        this.PublishToCluster(evt);
        await this.BroadcastAsync(evt.ExecutionId, evt.WorkflowId, evt.SendAsync).ConfigureAwait(false);

        if (evt.IsTerminal)
        {
            this.Finish(evt.ExecutionId);
        }
    }

    private async Task DeliverRemoteAsync(RealTimeEventEnvelope envelope)
    {
        RealTimeClientEvent? evt = null;
        try
        {
            evt = RealTimeClientEvent.From(envelope);
        }
        catch (JsonException ex)
        {
            this.logger.LogWarning(ex, "📡 Ignoring an unreadable {Kind} real-time event from another node for execution {ExecutionId}~", envelope.Kind, envelope.ExecutionId);
            return;
        }

        if (evt is null)
        {
            this.logger.LogWarning("📡 Ignoring a real-time event of unknown kind {Kind} from another node for execution {ExecutionId}~", (int)envelope.Kind, envelope.ExecutionId);
            return;
        }

        await this.BroadcastAsync(evt.ExecutionId, evt.WorkflowId, evt.SendAsync).ConfigureAwait(false);
    }

    private void PublishToCluster(RealTimeClientEvent evt)
    {
        if (this.mediator is null)
        {
            return;
        }

        try
        {
            // Tell never waits; the mediator sends to every other node's receiver (not this one)~
            this.mediator.Tell(new SendToAll("/user/" + ReceiverName, evt.ToEnvelope(), excludeSelf: true));
            Interlocked.Increment(ref this.published);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "📡 Could not share a real-time event with the other nodes~");
        }
    }

    private Task BroadcastAsync(Guid executionId, Guid? workflowId, Func<IWorkflowHubClient, Task> send)
    {
        var groups = new List<string>(3) { RealTimeGroups.Execution(executionId), RealTimeGroups.All };
        if (workflowId is Guid wf)
        {
            groups.Add(RealTimeGroups.Workflow(wf));
        }

        // Clients.Groups(list) delivers once per connection even if it belongs to several groups~
        return send(this.hub.Clients.Groups(groups));
    }

    private async Task<Guid?> ResolveWorkflowIdAsync(Guid executionId, CancellationToken ct)
    {
        var now = this.time.GetUtcNow();
        if (this.executionToWorkflow.TryGetValue(executionId, out var cached))
        {
            if (!cached.Finished)
            {
                cached.ExpiresAt = now + IdleTtl;
            }

            return cached.WorkflowId;
        }

        var history = this.services.GetService(typeof(IExecutionHistoryRepository)) as IExecutionHistoryRepository;
        if (history is null)
        {
            return null;
        }

        try
        {
            var record = await history.GetExecutionAsync(executionId, ct).ConfigureAwait(false);
            if (record is not null)
            {
                this.executionToWorkflow[executionId] = new WorkflowIdEntry(record.WorkflowId, now + IdleTtl);
                return record.WorkflowId;
            }
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "📡 Could not resolve workflow id for execution {ExecutionId}~", executionId);
        }

        return null;
    }

    /// <summary>
    /// A run's workflow id stays cached for a short grace after its terminal event (a straggler
    /// event still finds it), then goes; entries of runs that never end go after an idle hour.
    /// </summary>
    private void Finish(Guid executionId)
    {
        var now = this.time.GetUtcNow();
        if (this.executionToWorkflow.TryGetValue(executionId, out var entry))
        {
            entry.Finished = true;
            entry.ExpiresAt = now + FinishedGrace;
        }

        foreach (var pair in this.executionToWorkflow)
        {
            if (pair.Value.ExpiresAt <= now)
            {
                this.executionToWorkflow.TryRemove(pair.Key, out _);
            }
        }
    }

    private sealed class WorkflowIdEntry
    {
        public WorkflowIdEntry(Guid workflowId, DateTimeOffset expiresAt)
        {
            this.WorkflowId = workflowId;
            this.ExpiresAt = expiresAt;
        }

        public Guid WorkflowId { get; }

        public DateTimeOffset ExpiresAt { get; set; }

        public bool Finished { get; set; }
    }

    /// <summary>
    /// 📡 A tiny Akka actor that forwards subscribed <c>EventStream</c> messages into the bridge's
    /// channel for off-thread processing~ ✨.
    /// </summary>
    private sealed class EventForwarder : UntypedActor
    {
        private readonly ChannelWriter<object> writer;

        public EventForwarder(ChannelWriter<object> writer) => this.writer = writer;

        protected override void OnReceive(object message) => this.writer.TryWrite(message);
    }

    /// <summary>
    /// 📡 Phase 4.4 — registers with DistributedPubSub so other nodes can send it events, and hands
    /// what arrives to the same channel (and so the same ordered consumer) as local events.
    /// </summary>
    private sealed class RemoteEventReceiver : UntypedActor
    {
        private readonly ChannelWriter<object> writer;
        private readonly IActorRef mediator;

        public RemoteEventReceiver(ChannelWriter<object> writer, IActorRef mediator)
        {
            this.writer = writer;
            this.mediator = mediator;
        }

        protected override void PreStart() => this.mediator.Tell(new Put(this.Self));

        protected override void OnReceive(object message)
        {
            if (message is RealTimeEventEnvelope)
            {
                this.writer.TryWrite(message);
            }
        }
    }
}
