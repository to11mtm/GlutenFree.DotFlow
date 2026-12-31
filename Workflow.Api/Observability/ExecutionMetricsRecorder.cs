// <copyright file="ExecutionMetricsRecorder.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Observability;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;

/// <summary>
/// 📈 §9.3 — records every run's terminal outcome on <see cref="IWorkflowMetrics"/>, whatever started
/// it (async API, sync API, webhook). It listens to the terminal events the executor publishes on the
/// Akka <c>EventStream</c> (§12.1), so there's one place that sees "a run finished". Before this,
/// only the wait-for-result path recorded outcomes, so <c>executions_active</c> never dropped for
/// async/webhook runs and the hot-reload drain gate reported activity forever~ ✨.
/// </summary>
/// <remarks>
/// "Started" is still recorded where a run is submitted (the execution service and the webhook
/// launcher), because that's known synchronously. Each submitted run publishes exactly one terminal
/// event: <see cref="WorkflowCompleted"/>, or <see cref="WorkflowFailed"/> — a user cancel arrives as
/// <see cref="WorkflowFailed"/> with an <see cref="OperationCanceledException"/>. Paused runs stay active.
/// <para>
/// Phase 4.4 — with clustering on, a run may execute on another node than the one that took the
/// request, so submission records nothing and this recorder counts a run as started when the node it
/// executes on sees it start running, and finished on its terminal event. A run that ends without
/// ever starting (it failed before running) is counted as started and finished at once, so it never
/// leaves the gauge raised. Every node therefore counts the runs executing on it. A run that leaves the node
/// with no terminal event (released, or taken by another node) is dropped from the gauge on the entity's
/// local <see cref="ExecutionLeftNode"/> message, with no outcome counted.
/// </para>
/// </remarks>
public sealed class ExecutionMetricsRecorder : IHostedService
{
    private readonly IServiceProvider services;
    private readonly IWorkflowMetrics metrics;
    private readonly bool clustered;
    private ActorSystem? system;
    private IActorRef? listener;

    /// <summary>Initializes a new instance of the <see cref="ExecutionMetricsRecorder"/> class.</summary>
    /// <param name="services">The root service provider (the actor system is resolved at start).</param>
    /// <param name="metrics">The metrics to record into.</param>
    /// <param name="cluster">The cluster options; with clustering enabled runs are counted where they execute.</param>
    public ExecutionMetricsRecorder(IServiceProvider services, IWorkflowMetrics metrics, ClusterOptions? cluster = null)
    {
        this.services = services;
        this.metrics = metrics;
        this.clustered = cluster is { Enabled: true };
    }

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        this.system = this.services.GetRequiredService<ActorSystem>();
        this.listener = this.system.ActorOf(Props.Create(() => new TerminalListener(this.metrics, this.clustered)), "execution-metrics-recorder");
        this.system.EventStream.Subscribe(this.listener, typeof(WorkflowCompleted));
        this.system.EventStream.Subscribe(this.listener, typeof(WorkflowFailed));
        this.system.EventStream.Subscribe(this.listener, typeof(ExecutionLeftNode));
        this.system.EventStream.Subscribe(this.listener, typeof(ExecutionStateChanged));

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        // Idempotent, and safe when the actor system already shut down first (hosted services stop in
        // reverse registration order, so the Akka host may be gone by now) — its actors are gone too~
        var listener = Interlocked.Exchange(ref this.listener, null);
        if (this.system is null || listener is null || this.system.WhenTerminated.IsCompleted)
        {
            return Task.CompletedTask;
        }

        this.system.EventStream.Unsubscribe(listener);
        this.system.Stop(listener);
        return Task.CompletedTask;
    }

    /// <summary>Maps terminal events to metric outcomes (counters are thread-safe).</summary>
    private sealed class TerminalListener : ReceiveActor
    {
        private readonly IWorkflowMetrics metrics;
        private readonly HashSet<Guid> running = new();

        public TerminalListener(IWorkflowMetrics metrics, bool clustered)
        {
            this.metrics = metrics;
            this.Receive<WorkflowCompleted>(m =>
            {
                if (clustered)
                {
                    this.Finish(m.ExecutionId);
                }

                metrics.RecordCompleted();
            });
            this.Receive<WorkflowFailed>(m =>
            {
                if (clustered)
                {
                    this.Finish(m.ExecutionId);
                }

                if (m.Error is OperationCanceledException)
                {
                    metrics.RecordCancelled();
                }
                else
                {
                    metrics.RecordFailed();
                }
            });

            if (clustered)
            {
                this.Receive<ExecutionStateChanged>(m =>
                {
                    if (m.OldState == ExecutionState.Pending && m.NewState == ExecutionState.Running && this.running.Add(m.ExecutionId))
                    {
                        metrics.RecordStarted();
                    }

                    // After a wait it goes on, or it ends without having gone on. It was counted as started when it was.
                    else if (m.OldState == ExecutionState.Waiting && this.running.Add(m.ExecutionId))
                    {
                        metrics.RecordContinued();
                    }
                });

                // Released or taken by another node: no outcome here. A run this node never counted changes nothing.
                this.Receive<ExecutionLeftNode>(m =>
                {
                    if (this.running.Remove(m.ExecutionId))
                    {
                        metrics.RecordAbandoned();
                    }
                });
            }
            else
            {
                // An executor stood down (the run is another's, or had already ended), or the run is parked.
                this.Receive<ExecutionLeftNode>(_ => metrics.RecordAbandoned());

                // The start is counted where the request came in. A parked run goes on, or ends without having gone on.
                this.Receive<ExecutionStateChanged>(m =>
                {
                    if (m.OldState == ExecutionState.Waiting)
                    {
                        metrics.RecordContinued();
                    }
                });
            }
        }

        // A terminal event for a run this node never saw start still needs its started count first,
        // or the decrement would take another run's place in the gauge~
        private void Finish(Guid executionId)
        {
            if (!this.running.Remove(executionId))
            {
                this.metrics.RecordStarted();
            }
        }
    }
}
