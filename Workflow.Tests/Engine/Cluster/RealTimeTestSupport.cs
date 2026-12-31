// <copyright file="RealTimeTestSupport.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using System.Collections.Concurrent;
using Akka.Actor;
using Akka.Cluster.Tools.PublishSubscribe;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Workflow.Api.Contracts.RealTime;
using Workflow.Api.RealTime;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>One call a bridge made on the hub: the groups it addressed and the event it sent.</summary>
public sealed record Delivery(IReadOnlyList<string> Groups, string Method, object Payload);

/// <summary>A hub context whose clients only record what the bridge sends them.</summary>
public sealed class RecordingHubContext : IHubContext<WorkflowHub, IWorkflowHubClient>
{
    private readonly ConcurrentQueue<Delivery> deliveries = new();

    public RecordingHubContext() => this.Clients = new RecordingHubClients(this.deliveries);

    public IHubClients<IWorkflowHubClient> Clients { get; }

    public IGroupManager Groups => throw new NotSupportedException();

    public IReadOnlyList<Delivery> For(Guid executionId)
        => this.deliveries.Where(d => ExecutionIdOf(d.Payload) == executionId).ToList();

    private sealed class RecordingHubClients : IHubClients<IWorkflowHubClient>
    {
        private readonly ConcurrentQueue<Delivery> sink;

        public RecordingHubClients(ConcurrentQueue<Delivery> sink) => this.sink = sink;

        public IWorkflowHubClient All => throw new NotSupportedException();

        public IWorkflowHubClient AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();

        public IWorkflowHubClient Client(string connectionId) => throw new NotSupportedException();

        public IWorkflowHubClient Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();

        public IWorkflowHubClient Group(string groupName) => throw new NotSupportedException();

        public IWorkflowHubClient GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();

        public IWorkflowHubClient Groups(IReadOnlyList<string> groupNames) => new RecordingClient(groupNames, this.sink);

        public IWorkflowHubClient User(string userId) => throw new NotSupportedException();

        public IWorkflowHubClient Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();
    }

    private static Guid ExecutionIdOf(object payload) => payload switch
    {
        ExecutionStartedEvent e => e.ExecutionId,
        ExecutionCompletedEvent e => e.ExecutionId,
        ExecutionFailedEvent e => e.ExecutionId,
        ExecutionCancelledEvent e => e.ExecutionId,
        NodeStartedEvent e => e.ExecutionId,
        NodeCompletedEvent e => e.ExecutionId,
        NodeFailedEvent e => e.ExecutionId,
        ExecutionProgressEvent e => e.ExecutionId,
        StreamProgressEvent e => e.ExecutionId,
        NodeWaitingEvent e => e.ExecutionId,
        ExecutionWaitingEvent e => e.ExecutionId,
        ExecutionContinuedEvent e => e.ExecutionId,
        _ => Guid.Empty,
    };

    private sealed class RecordingClient : IWorkflowHubClient
    {
        private readonly IReadOnlyList<string> groups;
        private readonly ConcurrentQueue<Delivery> sink;

        public RecordingClient(IReadOnlyList<string> groups, ConcurrentQueue<Delivery> sink)
        {
            this.groups = groups;
            this.sink = sink;
        }

        public Task ExecutionStarted(ExecutionStartedEvent e) => this.Add(nameof(ExecutionStarted), e);

        public Task ExecutionCompleted(ExecutionCompletedEvent e) => this.Add(nameof(ExecutionCompleted), e);

        public Task ExecutionFailed(ExecutionFailedEvent e) => this.Add(nameof(ExecutionFailed), e);

        public Task ExecutionCancelled(ExecutionCancelledEvent e) => this.Add(nameof(ExecutionCancelled), e);

        public Task NodeStarted(NodeStartedEvent e) => this.Add(nameof(NodeStarted), e);

        public Task NodeCompleted(NodeCompletedEvent e) => this.Add(nameof(NodeCompleted), e);

        public Task NodeFailed(NodeFailedEvent e) => this.Add(nameof(NodeFailed), e);

        public Task ExecutionProgress(ExecutionProgressEvent e) => this.Add(nameof(ExecutionProgress), e);

        public Task StreamProgress(StreamProgressEvent e) => this.Add(nameof(StreamProgress), e);

        public Task NodeWaiting(NodeWaitingEvent e) => this.Add(nameof(NodeWaiting), e);

        public Task ExecutionWaiting(ExecutionWaitingEvent e) => this.Add(nameof(ExecutionWaiting), e);

        public Task ExecutionContinued(ExecutionContinuedEvent e) => this.Add(nameof(ExecutionContinued), e);

        public Task ExecutionSnapshot(ExecutionSnapshotEvent e) => throw new NotSupportedException();

        private Task Add(string method, object payload)
        {
            this.sink.Enqueue(new Delivery(this.groups, method, payload));
            return Task.CompletedTask;
        }
    }
}

/// <summary>A logger that keeps what was logged.</summary>
public sealed class RecordingLogger<T> : ILogger<T>
{
    private readonly ConcurrentQueue<string> lines = new();

    public IReadOnlyList<string> Lines => this.lines.ToArray();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => this.lines.Enqueue($"{logLevel}: {formatter(state, exception)}");
}

/// <summary>A clock the test moves by hand.</summary>
public sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => this.now;

    public void Advance(TimeSpan by) => this.now += by;
}

/// <summary>A node with a bridge, a recording hub and a history that knows which workflow each run belongs to.</summary>
public sealed class BridgeNode
{
    private readonly Mock<IExecutionHistoryRepository> history = new();
    private readonly Dictionary<Guid, Guid> workflows = new();

    public BridgeNode(ActorSystem system, bool clustered, TimeProvider? time = null)
    {
        this.System = system;
        this.history
            .Setup(h => h.GetExecutionSummaryAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => this.workflows.TryGetValue(id, out var wf)
                ? new ExecutionRecord(id, wf, ExecutionState.Running, DateTimeOffset.UtcNow)
                : null);
        var services = new ServiceCollection()
            .AddSingleton(system)
            .AddSingleton(this.history.Object)
            .BuildServiceProvider();
        this.Bridge = new ExecutionEventBridge(services, this.Hub, this.Logger, clustered ? new ClusterOptions { Enabled = true } : null, time);
    }

    public ActorSystem System { get; }

    public RecordingHubContext Hub { get; } = new();

    public RecordingLogger<ExecutionEventBridge> Logger { get; } = new();

    public ExecutionEventBridge Bridge { get; }

    /// <summary>Gets how many times the bridge went to the database for a workflow id.</summary>
    public int HistoryReads => this.history.Invocations.Count;

    public void Knows(Guid executionId, Guid workflowId) => this.workflows[executionId] = workflowId;

    public Task StartAsync() => this.Bridge.StartAsync(CancellationToken.None);

    public Task StopAsync() => this.Bridge.StopAsync(CancellationToken.None);

    public void Publish(object message) => this.System.EventStream.Publish(message);
}

/// <summary>Stands in for a bridge on a third node: registers at the receiver path and keeps the envelopes it is sent.</summary>
internal sealed class EnvelopeProbe : UntypedActor
{
    private readonly ConcurrentQueue<RealTimeEventEnvelope> received;

    public EnvelopeProbe(ConcurrentQueue<RealTimeEventEnvelope> received) => this.received = received;

    protected override void PreStart() => DistributedPubSub.Get(Context.System).Mediator.Tell(new Put(this.Self));

    protected override void OnReceive(object message)
    {
        if (message is RealTimeEventEnvelope envelope)
        {
            this.received.Enqueue(envelope);
        }
    }
}

internal static class Wait
{
    public static async Task UntilAsync(Func<bool> condition, string what, TimeSpan? timeout = null)
    {
        var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(60));
        while (!condition())
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException($"Timed out waiting for {what}.");
            }

            await Task.Delay(20);
        }
    }
}
