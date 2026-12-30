// <copyright file="WorkflowSupervisor.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Actors;

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Akka.Event;
using Akka.Pattern;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Engine.Models;
using Workflow.Engine.Serialization;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Builtin.Flow;
using Workflow.Modules.Validation;
using Workflow.Persistence.Abstractions;

/// <summary>
/// Top-level supervisor actor responsible for managing workflow lifecycle.
/// This actor creates and supervises WorkflowExecutor actors for each workflow instance~ 🎭✨.
/// </summary>
/// <remarks>
/// <para>
/// The WorkflowSupervisor is the entry point for all workflow operations. It maintains
/// a registry of active workflow executions and routes messages to the appropriate
/// WorkflowExecutor actors.
/// </para>
/// <para>
/// CopilotNote: This actor uses the "one-actor-per-workflow" pattern for isolation.
/// Each workflow execution gets its own WorkflowExecutor actor as a child, which
/// enables independent failure handling and resource management~ 💖.
/// </para>
/// </remarks>
public partial class WorkflowSupervisor : ReceiveActor
{
    private readonly ILoggingAdapter log;
    private readonly IServiceProvider serviceProvider;
    private readonly ActiveExecutors activeWorkflows = new();
    private readonly IActorLifecycleHooks _lifecycleHooks;
    private readonly IWorkflowRepository? _workflowRepository;
    private readonly ExecutionRegionHandle? executionRegion;

    /// <summary>
    /// Initializes a new instance of the <see cref="WorkflowSupervisor"/> class.
    /// Sets up message handlers and supervision strategy~ UwU.
    /// </summary>
    /// <param name="serviceProvider">Service provider for dependency injection.</param>
    public WorkflowSupervisor(IServiceProvider serviceProvider)
    {
        this.serviceProvider = serviceProvider;
        this.log = Context.GetLogger();
        this._lifecycleHooks = serviceProvider.GetService(typeof(IActorLifecycleHooks)) as IActorLifecycleHooks
            ?? NullActorLifecycleHooks.Instance;
        this._workflowRepository = serviceProvider.GetService(typeof(IWorkflowRepository)) as IWorkflowRepository;

        // Present only when clustering is on: runs then live in sharded entities, not in this actor.
        this.executionRegion = serviceProvider.GetService(typeof(ExecutionRegionHandle)) as ExecutionRegionHandle;
        this.localWaits = this.executionRegion is null ? serviceProvider.GetService(typeof(LocalWaitServices)) as LocalWaitServices : null;

        // Handle workflow instance creation
        Receive<CreateWorkflowInstance>(msg => HandleCreateWorkflowInstance(msg));
        Receive<CreateWorkflowInstanceResolved>(msg => HandleCreateWorkflowInstanceResolved(msg));
        Receive<RevisionUnavailable>(msg => msg.Requester.Tell(new Status.Failure(msg.Error)));

        // Handle workflow status queries
        Receive<GetWorkflowStatus>(msg => HandleGetWorkflowStatus(msg));

        // Handle workflow cancellation
        Receive<CancelExecution>(msg => HandleCancelExecution(msg));

        // Waits: WorkflowSupervisor.Waits.cs
        Receive<WaitAnswered>(HandleWaitAnswered);
        Receive<WakeExecution>(HandleWakeExecution);
        Receive<ParkedRunCancelled>(msg => msg.Publish(Context.System.EventStream));
        Receive<ExecutionParked>(HandleExecutionParked);
        Receive<ParkedRunTaken>(HandleParkedRunTaken);
        Receive<ParkedCancelTried>(HandleParkedCancelTried);
        Receive<FindDue>(_ => StartFindingDue());
        Receive<DueFound>(HandleDueFound);

        // Handle child actor termination (death watch)
        Receive<Terminated>(msg => HandleTerminated(msg));

        // Handle graceful shutdown request~ 🛑🌸
        Receive<GracefulShutdown>(msg => HandleGracefulShutdown(msg));

        this.log.Info("🎭 WorkflowSupervisor started and ready to manage workflows! UwU");
    }

    /// <summary>Gets what the supervisor still remembers about runs, for tests: all 0 when no run is in memory.</summary>
    internal (int Executions, int Actors, int Waits, int Undecided) Remembered
        => (this.activeWorkflows.Count, this.activeWorkflows.ActorCount, this.waitsOfRuns.Count, this.undecided.Count);

    /// <summary>
    /// Creates Props for spawning a WorkflowSupervisor actor.
    /// Use this factory method for proper dependency injection~ 💝.
    /// </summary>
    /// <param name="serviceProvider">Service provider for DI.</param>
    /// <returns>Props configuration for actor creation.</returns>
    public static Props Props(IServiceProvider serviceProvider)
    {
        return Akka.Actor.Props.Create(() => new WorkflowSupervisor(serviceProvider));
    }

    /// <summary>
    /// Configures the supervision strategy for child WorkflowExecutor actors.
    /// Implements resilient error handling with restart limits~ 🛡️.
    /// </summary>
    /// <returns>The supervision strategy.</returns>
    protected override SupervisorStrategy SupervisorStrategy()
    {
        return ExecutorSupervision.Create(this.log, Context);
    }

    /// <summary>
    /// Lifecycle hook called when the actor is starting.
    /// Performs initialization tasks~ 🌸.
    /// </summary>
    protected override void PreStart()
    {
        base.PreStart();
        this.log.Info("✨ WorkflowSupervisor initializing...");
        StartLookingForDueRuns();
        this._lifecycleHooks.OnPreStart(CreateLifecycleContext());
    }

    /// <summary>
    /// Lifecycle hook called when the actor is stopping.
    /// Performs cleanup tasks — cancels all active workflows and releases resources~ 🧹.
    /// </summary>
    protected override void PostStop()
    {
        this.log.Info(
            "👋 WorkflowSupervisor stopping. Active workflows: {Count}",
            this.activeWorkflows.Count);

        StopLookingForDueRuns();

        // Cancel all active workflows on shutdown
        foreach (var (executionId, executor) in this.activeWorkflows)
        {
            this.log.Info("🛑 Cancelling workflow {ExecutionId} due to supervisor shutdown", executionId);
            executor.Tell(new CancelExecution(executionId));
        }

        this.activeWorkflows.Clear();
        this._lifecycleHooks.OnPostStop(CreateLifecycleContext());
        base.PostStop();
    }

    /// <summary>
    /// Lifecycle hook called before the actor restarts due to a supervision directive.
    /// Preserves active workflow references so they can be re-tracked after restart~ 🔄✨.
    /// </summary>
    /// <remarks>
    /// CopilotNote: During <c>PreRestart</c>, we log the failure reason and let children
    /// continue running (by NOT calling <c>base.PreRestart</c> which would stop all children).
    /// The active workflow dictionary is preserved because it's rebuilt in <c>PostRestart</c>
    /// from still-alive child actor references. UwU 💖.
    /// </remarks>
    /// <param name="reason">The exception that caused the restart.</param>
    /// <param name="message">The message being processed when the failure occurred.</param>
    protected override void PreRestart(Exception reason, object message)
    {
        this.log.Warning(
            "🔄 WorkflowSupervisor restarting due to: {Error}. Preserving {Count} active workflows~ UwU",
            reason.Message,
            this.activeWorkflows.Count);

        this._lifecycleHooks.OnPreRestart(CreateLifecycleContext(), reason, message);

        // Do NOT call base.PreRestart — that would stop all children!
        // We want child WorkflowExecutor actors to survive the supervisor restart~ 💖
        PostStop();
    }

    /// <summary>
    /// Lifecycle hook called after the actor restarts.
    /// Re-watches any surviving child actors to restore death-watch tracking~ 🌸✨.
    /// </summary>
    /// <remarks>
    /// CopilotNote: After restart, the actor's constructor runs again (clearing fields),
    /// but child actors may still be alive. We iterate <c>Context.GetChildren()</c> to
    /// rebuild the tracking dictionary from surviving children. Kawaii recovery! 💕.
    /// </remarks>
    /// <param name="reason">The exception that caused the restart.</param>
    protected override void PostRestart(Exception reason)
    {
        base.PostRestart(reason);

        // Rebuild active workflow tracking from surviving children~ 🔄
        foreach (var child in Context.GetChildren())
        {
            // Extract execution ID from actor name (format: "executor-{guid:N}")
            var name = child.Path.Name;
            if (name.StartsWith("executor-") && Guid.TryParse(name.Substring("executor-".Length), out var executionId))
            {
                this.activeWorkflows.Set(executionId, child);
                Context.Watch(child);
                this.log.Info("🔄 Re-tracked surviving workflow executor: {ExecutionId}", executionId);
            }
        }

        this.log.Info(
            "✅ WorkflowSupervisor restarted successfully. Re-tracked {Count} workflows~ 🎉",
            this.activeWorkflows.Count);

        this._lifecycleHooks.OnPostRestart(CreateLifecycleContext(), reason);
    }

    /// <summary>
    /// Handles the CreateWorkflowInstance message.
    /// Creates a new WorkflowExecutor child actor and starts the workflow~ 🚀.
    /// </summary>
    /// <param name="message">The create workflow message.</param>
    private void HandleCreateWorkflowInstance(CreateWorkflowInstance message)
    {
        var requester = Sender;

        if (message.Revision is { } revision)
        {
            this.ResolveRevision(requester, message, revision);
            return;
        }

        if (this._workflowRepository == null)
        {
            this.HandleCreateWorkflowInstanceResolved(
                new CreateWorkflowInstanceResolved(requester, message, message.Definition));
            return;
        }

        Task.Run(
            async () =>
            {
                try
                {
                    var storedDefinition = await this._workflowRepository.GetByIdAsync(message.WorkflowId)
                        .ConfigureAwait(false);

                    return new CreateWorkflowInstanceResolved(
                        requester,
                        message,
                        storedDefinition ?? message.Definition);
                }
                catch (Exception ex)
                {
                    return new CreateWorkflowInstanceResolved(requester, message, message.Definition, ex.Message);
                }
            }).PipeTo(Self);
    }

    // The caller asked for one particular revision: run that or nothing. Falling back to another definition, as a
    // normal start may, would silently run something else.
    private void ResolveRevision(IActorRef requester, CreateWorkflowInstance message, int revision)
    {
        var repository = this._workflowRepository;
        Task.Run(
            async () =>
            {
                try
                {
                    var definition = repository is { SupportsRevisions: true }
                        ? await repository.GetRevisionAsync(message.WorkflowId, revision).ConfigureAwait(false)
                        : throw new NotSupportedException("This server's store keeps no workflow revisions.");
                    return definition is null
                        ? new RevisionUnavailable(requester, new InvalidOperationException($"Workflow '{message.WorkflowId}' has no revision {revision}."))
                        : (object)new CreateWorkflowInstanceResolved(requester, message, definition);
                }
                catch (Exception ex)
                {
                    return new RevisionUnavailable(
                        requester,
                        new InvalidOperationException($"Revision {revision} of workflow '{message.WorkflowId}' could not be loaded: {ex.Message}", ex));
                }
            }).PipeTo(Self);
    }

    // The types of its waits are in the database, so they are looked up before the rest is checked.
    private void CheckWaitTypes(CreateWorkflowInstanceResolved resolution, IWaitTypes types)
        => Task.Run(
            async () =>
            {
                try
                {
                    var errors = await WaitTypeChecker.CheckAsync(resolution.Definition, types).ConfigureAwait(false);
                    return resolution with { WaitTypeErrors = errors.Select(e => e.Message).ToList() };
                }
                catch (Exception ex)
                {
                    return resolution with { WaitTypeErrors = new[] { $"The types of its waits could not be looked up: {ex.Message}" } };
                }
            }).PipeTo(Self);

    private void HandleCreateWorkflowInstanceResolved(CreateWorkflowInstanceResolved resolution)
    {
        if (resolution.WaitTypeErrors is null
            && WaitModule.TypesIn(resolution.Definition).Count > 0
            && this.serviceProvider.GetService(typeof(IWaitTypes)) is IWaitTypes types)
        {
            this.CheckWaitTypes(resolution, types);
            return;
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(resolution.Error))
            {
                this.log.Warning(
                    "⚠️ Failed to load stored workflow definition for {WorkflowId}: {Error}. Falling back to provided definition~",
                    resolution.Message.WorkflowId,
                    resolution.Error);
            }

            this.log.Info(
                "📝 Creating workflow instance for workflow {WorkflowId}: {WorkflowName}",
                resolution.Message.WorkflowId,
                resolution.Definition.Name);

            // Validate workflow definition
            var validator = this.serviceProvider.GetRequiredService<Workflow.Core.Abstractions.WorkflowValidator>();
            var validationResult = validator.Validate(resolution.Definition);
            var unknownModuleErrors = this.UnknownModuleErrors(resolution.Definition);
            unknownModuleErrors.AddRange(this.ModuleConfigurationErrors(resolution.Definition));
            unknownModuleErrors.AddRange(Workflow.Modules.Validation.WaitPlacementChecker.Check(resolution.Definition).Select(e => e.Message));
            unknownModuleErrors.AddRange(Workflow.Modules.Validation.SignalAddressChecker.Check(resolution.Definition).Select(e => e.Message));
            unknownModuleErrors.AddRange(resolution.WaitTypeErrors ?? Array.Empty<string>());

            if (!validationResult.IsValid || unknownModuleErrors.Count > 0)
            {
                var errorMessages = string.Join(
                    ", ",
                    validationResult.Errors.Select(e => e.ToString()).Concat(unknownModuleErrors));
                this.log.Error(
                    "❌ Workflow validation failed for {WorkflowId}: {Errors}",
                    resolution.Message.WorkflowId,
                    errorMessages);

                resolution.Requester.Tell(new Status.Failure(
                    new InvalidOperationException($"Workflow validation failed: {errorMessages}")));
                return;
            }

            // The id the run was accepted under, if somebody did
            var executionId = resolution.Message.ExecutionId ?? Guid.NewGuid();

            if (this.executionRegion is not null)
            {
                this.PlaceInCluster(executionId, resolution);
                return;
            }

            // Asked for twice (a repeated request): it is one run. Checked here, because two requests can both
            // have waited for the definition.
            if (this.activeWorkflows.Contains(executionId) || this.undecided.ContainsKey(executionId))
            {
                resolution.Requester.Tell(new WorkflowInstanceCreated(executionId, resolution.Message.WorkflowId, AlreadyStarted: true));
                return;
            }

            var inputsDict = new Dictionary<string, object?>(
                resolution.Message.Inputs.Select(kv => new KeyValuePair<string, object?>(kv.Key, kv.Value)));
            var executor = this.CreateExecutor(executionId, resolution.Definition, inputsDict, resolution.Message.StartOptions, resumeFrom: null);

            this.log.Info(
                "✅ Workflow executor created for execution {ExecutionId}. Total active: {Count}",
                executionId,
                this.activeWorkflows.Count);

            // Reply with execution ID
            resolution.Requester.Tell(new WorkflowInstanceCreated(executionId, resolution.Message.WorkflowId));

            // Automatically start execution
            executor.Tell(new StartExecution(executionId));
        }
        catch (Exception ex)
        {
            this.log.Error(ex, "💥 Failed to create workflow instance: {Error}", ex.Message);
            resolution.Requester.Tell(new Status.Failure(ex));
        }
    }

    // Creates the child of a run, watches it and remembers it.
    private IActorRef CreateExecutor(
        Guid executionId,
        WorkflowDefinition definition,
        Dictionary<string, object?> inputs,
        ExecutionStartOptions? startOptions,
        ExecutionCheckpoint? resumeFrom)
    {
        var waits = this.WaitsOf(executionId, definition.Id, parkedBefore: resumeFrom is not null);
        var executor = Context.ActorOf(
            WorkflowExecutor.Props(executionId, definition, inputs, this.serviceProvider, startOptions, resumeFrom: resumeFrom, waits: waits),
            $"executor-{executionId:N}");
        Context.Watch(executor);
        this.activeWorkflows.Set(executionId, executor);
        return executor;
    }

    /// <summary>
    /// Clustering on: hands the run to the shard region; the entity answers the requester directly.
    /// The message is checked here first because remoting only logs a serialization failure, which
    /// would leave the caller waiting for a timeout.
    /// </summary>
    private void PlaceInCluster(Guid executionId, CreateWorkflowInstanceResolved resolution)
    {
        var place = new PlaceExecution(
            executionId,
            new CreateWorkflowInstance(
                resolution.Message.WorkflowId,
                resolution.Definition,
                resolution.Message.Inputs,
                resolution.Message.StartOptions));

        try
        {
            WorkflowMessagePackSerializer.EnsureSendable(place);
        }
        catch (Exception ex)
        {
            this.log.Warning("⚠️ Workflow {WorkflowId} can't be sent to another node: {Error}", resolution.Message.WorkflowId, ex.Message);
            resolution.Requester.Tell(new Status.Failure(ex));
            return;
        }

        this.executionRegion!.Region.Tell(place, resolution.Requester);
    }

    private sealed record RevisionUnavailable(IActorRef Requester, Exception Error);

    private sealed record CreateWorkflowInstanceResolved(
        IActorRef Requester,
        CreateWorkflowInstance Message,
        WorkflowDefinition Definition,
        string? Error = null,
        IReadOnlyList<string>? WaitTypeErrors = null);

    /// <summary>
    /// Handles the GetWorkflowStatus message.
    /// Forwards the status request to the appropriate WorkflowExecutor~ 📊.
    /// </summary>
    /// <param name="message">The status query message.</param>
    private void HandleGetWorkflowStatus(GetWorkflowStatus message)
    {
        if (this.executionRegion is not null)
        {
            this.executionRegion.Region.Forward(message);
            return;
        }

        if (this.HoldWhileUndecided(message.ExecutionId, message))
        {
            return;
        }

        if (this.activeWorkflows.TryGet(message.ExecutionId, out var executor))
        {
            this.log.Debug("🔍 Forwarding status request for execution {ExecutionId}", message.ExecutionId);
            executor.Forward(message);
        }
        else
        {
            this.log.Warning("⚠️ Status requested for unknown execution {ExecutionId}", message.ExecutionId);
            Sender.Tell(new Status.Failure(
                new InvalidOperationException($"Execution {message.ExecutionId} not found")));
        }
    }

    /// <summary>
    /// Handles the CancelExecution message.
    /// Forwards the cancellation request to the appropriate WorkflowExecutor~ 🛑.
    /// </summary>
    /// <param name="message">The cancel execution message.</param>
    private void HandleCancelExecution(CancelExecution message)
    {
        if (this.executionRegion is not null)
        {
            this.executionRegion.Region.Forward(message);
            return;
        }

        if (this.HoldWhileUndecided(message.ExecutionId, message))
        {
            return;
        }

        if (this.activeWorkflows.TryGet(message.ExecutionId, out var executor))
        {
            this.log.Info("🛑 Forwarding cancellation request for execution {ExecutionId}", message.ExecutionId);
            executor.Forward(message);
        }
        else if (!this.CancelIfParked(message))
        {
            this.log.Warning("⚠️ Cancellation requested for unknown execution {ExecutionId}", message.ExecutionId);
            Sender.Tell(new Status.Failure(
                new InvalidOperationException($"Execution {message.ExecutionId} not found")));
        }
    }

    /// <summary>
    /// Handles the Terminated message when a child WorkflowExecutor stops.
    /// Cleans up tracking data and logs termination~ 💔.
    /// </summary>
    /// <param name="message">The termination message.</param>
    private void HandleTerminated(Terminated message)
    {
        if (this.activeWorkflows.TryRemove(message.ActorRef, out var executionId))
        {
            this.log.Info(
                "💀 Workflow executor terminated for execution {ExecutionId}. Active workflows: {Count}",
                executionId,
                this.activeWorkflows.Count);
            this.AfterExecutorStopped(executionId);
        }
        else
        {
            this.log.Warning("⚠️ Received Terminated message for unknown actor: {ActorPath}", message.ActorRef.Path);
        }
    }

    /// <summary>
    /// Handles the GracefulShutdown message.
    /// Cancels all active (non-terminal) workflows and responds when cleanup is done~ 🛑🌸.
    /// </summary>
    /// <remarks>
    /// <para>
    /// CopilotNote: This handler provides a clean shutdown path! It sends CancelExecution
    /// to every active workflow, clears the tracking dictionary, and tells the caller
    /// "we're done, uwu~". The timeout parameter is included for future use when we
    /// add cooperative cancellation (waiting for in-flight nodes). For now we just
    /// fire cancellations immediately. 💖.
    /// </para>
    /// </remarks>
    /// <param name="message">The graceful shutdown request.</param>
    private void HandleGracefulShutdown(GracefulShutdown message)
    {
        this.log.Info(
            "🛑🌸 Graceful shutdown requested (timeout: {Timeout}). Cancelling {Count} active workflow(s)~ UwU",
            message.Timeout,
            this.activeWorkflows.Count);

        var cancelledCount = 0;

        foreach (var (executionId, executor) in this.activeWorkflows.ToList())
        {
            this.log.Info(
                "🛑 Graceful shutdown: cancelling workflow {ExecutionId}",
                executionId);
            executor.Tell(new CancelExecution(executionId));
            cancelledCount++;
        }

        var completedCount = 0; // Already-terminal workflows were already removed from tracking
        this.activeWorkflows.Clear();

        var response = new GracefulShutdownComplete(
            CancelledCount: cancelledCount,
            CompletedCount: completedCount,
            Timestamp: DateTimeOffset.UtcNow);

        Sender.Tell(response);

        this.log.Info(
            "✅ Graceful shutdown complete: cancelled {CancelledCount} workflow(s)~ 🌸",
            cancelledCount);

        // Stop self after graceful shutdown~ 👋
        Context.Stop(Self);
    }

    /// <summary>
    /// Creates an <see cref="ActorLifecycleContext"/> for passing to lifecycle hooks~ 🌸.
    /// </summary>
    /// <returns>A context describing this actor instance.</returns>
    private ActorLifecycleContext CreateLifecycleContext()
    {
        return new ActorLifecycleContext(
            ActorPath: Self.Path.ToString(),
            ActorType: nameof(WorkflowSupervisor),
            Services: this.serviceProvider);
    }

    /// <summary>
    /// §12.5: lists nodes whose <c>ModuleId</c> isn't registered, so the run is rejected at submit
    /// time instead of failing mid-run. Only the unknown-id check (MA001) — not the full
    /// module-aware validation. Skipped when no <see cref="Workflow.Modules.Abstractions.IModuleRegistry"/> is registered.
    /// </summary>
    private List<string> UnknownModuleErrors(WorkflowDefinition definition)
    {
        var registry = this.serviceProvider.GetService<Workflow.Modules.Abstractions.IModuleRegistry>();
        if (registry is null)
        {
            return new List<string>();
        }

        return definition.Nodes
            .Where(n => !registry.HasModule(n.ModuleId))
            .Select(n => $"Node '{n.Id}' references unknown ModuleId '{n.ModuleId}'")
            .ToList();
    }

    /// <summary>
    /// §9.4: each node's module checks its own configuration before a run starts (on save these are
    /// only warnings). Unknown modules are reported by <see cref="UnknownModuleErrors"/> instead.
    /// </summary>
    private IEnumerable<string> ModuleConfigurationErrors(WorkflowDefinition definition)
    {
        var registry = this.serviceProvider.GetService<Workflow.Modules.Abstractions.IModuleRegistry>();
        if (registry is null)
        {
            yield break;
        }

        foreach (var node in definition.Nodes)
        {
            // Check the version the node will actually run (§9.4 — pins included). Unknown modules are
            // reported by UnknownModuleErrors; a missing pinned version fails the node at run time~
            var module = Workflow.Modules.ModuleResolution.Resolve(registry, node).Module;
            if (module is null)
            {
                continue;
            }

            foreach (var e in Workflow.Modules.Validation.ModuleConfigurationChecker.Check(node, module, atRunTime: true))
            {
                var property = e.PropertyName is { } p ? $" '{p}'" : string.Empty;
                yield return $"Node '{node.Id}'{property}: {e.Message}";
            }
        }
    }
}
