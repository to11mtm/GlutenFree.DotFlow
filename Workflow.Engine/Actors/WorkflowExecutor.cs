// <copyright file="WorkflowExecutor.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Actors;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Akka.Actor;
using Akka.Event;
using Akka.Pattern;
using LanguageExt;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Engine.Models;
using Workflow.Engine.Services;
using Workflow.Modules.Abstractions;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>
/// Actor responsible for executing a single workflow instance.
/// Orchestrates the execution graph, manages node actors, and tracks completion. 🎬✨.
/// </summary>
/// <remarks>
/// <para>
/// The WorkflowExecutor manages the lifecycle of a workflow execution. It creates
/// NodeExecutor child actors for each node, handles their completion/failure messages,
/// and determines when the overall workflow is complete.
/// </para>
/// <para>
/// CopilotNote: This actor implements the "executor" pattern - it coordinates many
/// child actors (NodeExecutors) to accomplish a larger goal (workflow execution).
/// The execution follows a topological order based on node dependencies~ 💖.
/// </para>
/// <para>
/// 📊 State tracking: All execution state lives in the immutable
/// <see cref="WorkflowExecutionContext"/>. Every transition publishes
/// <see cref="ExecutionStateChanged"/> and <see cref="NodeStateChanged"/>
/// events to parent + EventStream for observability. Snapshots are saved
/// on terminal states via <see cref="IExecutionStateStore"/>. UwU~ ✨.
/// </para>
/// </remarks>
public partial class WorkflowExecutor : ReceiveActor
{
    private readonly ILoggingAdapter _log;
    private readonly Guid _executionId;
    private readonly WorkflowDefinition _definition;
    private readonly Dictionary<string, object?> _workflowInputs;
    private readonly IServiceProvider _serviceProvider;
    private readonly string _triggeredBy;
    private readonly VariableWriteMode _variableWriteMode;

    /// <summary>
    /// The canonical execution state — immutable, snapshotable, and sugoi~ 📊✨
    /// Every mutation creates a new instance via <c>With*</c> helpers.
    /// </summary>
    private WorkflowExecutionContext _context;

    // Execution timing (actor-local, not persisted)
    private readonly Stopwatch _executionTimer = new();

    // Node actor tracking (actor-local runtime refs, not persisted)
    private readonly Dictionary<string, IActorRef> _nodeActors = new();
    // 🔀 Stage 7.2 — connections whose condition was false (or lost on priority)~
    private readonly System.Collections.Generic.HashSet<ConnectionDefinition> _inactiveEdges = new();

    // 🚑 §12.7 — UseErrorHandler: handler paths, and handler nodes that only run on error~
    private readonly ErrorHandlerCore _errorHandlers;
    private readonly IReadOnlySet<string> _errorOnlyNodes;

    private readonly Dictionary<string, Dictionary<string, object?>> _nodeOutputs = new();
    private readonly Dictionary<string, Dictionary<string, object?>> _nodeInputs = new();
    private LanguageExt.HashSet<string> _completedNodes;
    private LanguageExt.HashSet<string> _failedNodes;
    private LanguageExt.HashSet<string> _runningNodes;

    /// <summary>
    /// Nodes skipped by port-aware routing — downstream of an unactivated port.
    /// Counted as terminal for <see cref="IsWorkflowComplete"/> purposes~ ⏭️.
    /// CopilotNote: Phase 2.2.0a — populated by <see cref="TrySkipNodeDownstream"/>.
    /// </summary>
    private LanguageExt.HashSet<string> _skippedNodes;

    // Retry tracking — how many attempts each node has used, and its last error~ 🔄
    private readonly Dictionary<string, int> _nodeRetryAttempts = new();
    private readonly Dictionary<string, Exception> _lastNodeErrors = new();

    /// <summary>
    /// Port name validation errors collected at graph-build time.
    /// Checked in <see cref="HandleStartExecution"/> to fail fast before any node runs~ 🛡️.
    /// CopilotNote: Phase 2.2.0a — populated by <see cref="ValidateConnectionPorts"/>.
    /// </summary>
    private readonly List<string> _portValidationErrors = new();

    /// <summary>§12.4: shared boundary → retry / continue / fail decision (also used by SubGraphExecutor).</summary>
    private readonly NodeFailureCore _failureCore;

    /// <summary>§12.2: grace period + ack timeout for stopping a finished executor.</summary>
    private readonly ExecutorLifecycleOptions _lifecycleOptions;

    /// <summary>§12.2: persistence writes launched but not yet acknowledged (piped back to Self).</summary>
    private int _pendingPersistence;

    private const string NoLongerOwned = "this node no longer owns the run, so nothing was written";

    /// <summary>Whether this node still owns the run; <c>null</c> when clustering is off.</summary>
    private readonly Func<Task<bool>>? _stillOwned;

    /// <summary>Whether the parent was told that this ended run's history writes are done.</summary>
    private bool _endRecorded;

    /// <summary>§12.2: set once the run is Completed/Failed/Cancelled; the actor stops when writes drain.</summary>
    private bool _stopWhenDrained;

    /// <summary>§12.2: set once <see cref="ExecutorLifecycleOptions.TerminalGracePeriod"/> has passed.</summary>
    private bool _graceElapsed;

    /// <summary>
    /// Cancelable handles for pending scheduled retry messages.
    /// We track these so we can cancel them in PostStop to avoid memory leaks and
    /// orphaned scheduled messages (fixes AK1004 warning)~ 🧹✨.
    /// </summary>
    /// <remarks>
    /// CopilotNote: Each entry maps a nodeId → its ICancelable from ScheduleTellOnce.
    /// When the actor stops, we cancel all pending retries. When a retry fires, we
    /// remove the entry. Kawaii resource management! UwU 💖.
    /// </remarks>
    private readonly Dictionary<string, ICancelable> _pendingRetryCancellations = new();

    /// <summary>
    /// Per-execution CancellationTokenSource — cancelled when the workflow stops or fails.
    /// Passed to NodeExecutor children so cooperative cancellation propagates top-down~ 🔗.
    /// CopilotNote: Phase 2.2.0b — hierarchical cancellation. Disposed in PostStop~ 💖.
    /// </summary>
    private readonly CancellationTokenSource _executionCts = new();

    /// <summary>
    /// Stack of active loop scopes, innermost loop at the top.
    /// Pushed by PushLoopScope messages (sent by LoopModule in 2.2.2),
    /// popped by PopLoopScope~ 🔁.
    /// CopilotNote: Phase 2.2.0b infrastructure — NodeExecutionRecord is stamped with the
    /// current top of the stack when a node completes or fails~ 💖.
    /// </summary>
    private readonly Stack<LoopContext> _loopContextStack = new();

    /// <summary>
    /// §12.10: construct bookkeeping (requests waiting for their node to complete, construct actors
    /// still running) shared with <see cref="SubGraphExecutor"/>. <see cref="IsWorkflowComplete"/>
    /// waits while any construct is running~ 🧩.
    /// </summary>
    private readonly ConstructSpawnCore _constructs;

    // 🌊 Phase 5.1.3 — streaming regions, detected once per execution from connections + port
    // schemas. Null until first needed; empty for the overwhelming majority of workflows.
    private IReadOnlyList<Workflow.Engine.Streaming.StreamRegion>? _streamRegions;

    // 🧯 Stage 7.8 — a failed region stage → its region's last stage, until continue / handler / retry settles it~
    private readonly Dictionary<string, string> _regionStops = new(StringComparer.Ordinal);

    /// <summary>
    /// Stack of active error boundaries, innermost boundary at the top.
    /// Pushed by PushErrorBoundary messages (sent by TryCatch module in 2.2.4),
    /// popped by PopErrorBoundary~ 🛡️.
    /// CopilotNote: Phase 2.2.0b infrastructure — HandleNodeFailure walks this stack
    /// before entering the default fail-fast path~ 💖.
    /// </summary>
    private readonly Stack<ErrorBoundary> _boundaryStack = new();

    // Graph structure (built from connections, actor-local)
    private readonly Dictionary<string, List<string>> _nodeSuccessors = new();
    private readonly Dictionary<string, List<string>> _nodePredecessors = new();
    private readonly Dictionary<string, int> _inDegree = new();

    /// <summary>
    /// Shared port-aware routing core — initialised at the end of <see cref="BuildExecutionGraph"/>.
    /// Delegates <c>ExecuteReadySuccessors</c>, <c>TryFireSuccessor</c>, and
    /// <c>TrySkipNodeDownstream</c> to eliminate the copy-paste with <see cref="SubGraphExecutor"/>~ 🎯.
    /// CopilotNote: Phase 2.2.3-followup — dispatch-core extraction; no behaviour change.
    /// </summary>
    private DispatchCore? _dispatchCore;

    // State store for persistence snapshots (optional — resolved from DI)
    private readonly IExecutionStateStore? _stateStore;
    private readonly IExecutionHistoryRepository? _executionHistoryRepository;
    private readonly IVariableStore? _variableStore;

    // 🌱 V2/V3 — the variable map resolved from declarations + run inputs, and any warnings worth
    // logging once execution actually starts. Replaced after store hydration (V3).
    private InitialVariables.Resolution _seededVariables;

    // The moment execution started, held while variable hydration is in flight (V3).
    private DateTimeOffset _startedAt;

    /// <summary>
    /// Lifecycle hooks resolved from DI — allows consumers to inject custom behavior
    /// during PreStart, PostStop, PreRestart, and PostRestart~ 🌸💖.
    /// </summary>
    private readonly IActorLifecycleHooks _lifecycleHooks;

    // Pause flag — when true, no new nodes will be started~ ⏸️
    private bool _isPaused;

    /// <summary>
    /// Flag indicating whether the actor is in a restart cycle (PreRestart → PostStop → PostRestart).
    /// When true, PostStop skips full cleanup since PreRestart handles child preservation~ 🔄.
    /// </summary>
    /// <remarks>
    /// CopilotNote: This prevents PostStop from cancelling running nodes during a supervised
    /// restart. PreRestart sets this to true, PostStop checks it, and PostRestart resets it.
    /// Without this, we'd accidentally kill child actors we wanted to survive! UwU 💕.
    /// </remarks>
    private bool _isRestarting;
    private bool _executionRecordReady;

    /// <summary>
    /// Initializes a new instance of the <see cref="WorkflowExecutor"/> class.
    /// Sets up message handlers and builds the execution graph. UwU~.
    /// </summary>
    /// <param name="executionId">The unique execution ID.</param>
    /// <param name="definition">The workflow definition to execute.</param>
    /// <param name="inputs">Initial input values for the workflow.</param>
    /// <param name="serviceProvider">Service provider for dependency injection.</param>
    /// <param name="startOptions">Optional start options (caller identity, variable write mode).</param>
    /// <param name="checkpointSink">
    /// Where checkpoints go. With one, no node starts until a checkpoint covering it is saved; without
    /// one nothing is checkpointed and behaviour is unchanged.
    /// </param>
    /// <param name="resumeFrom">A checkpoint to continue from instead of starting the workflow afresh.</param>
    public WorkflowExecutor(
        Guid executionId,
        WorkflowDefinition definition,
        Dictionary<string, object?> inputs,
        IServiceProvider serviceProvider,
        ExecutionStartOptions? startOptions = null,
        IExecutionCheckpointSink? checkpointSink = null,
        ExecutionCheckpoint? resumeFrom = null,
        Func<Task<bool>>? stillOwned = null)
    {
        _log = Context.GetLogger();
        _executionId = executionId;
        _definition = definition;
        _checkpointSink = checkpointSink;
        _stillOwned = stillOwned;
        _resumeFrom = resumeFrom;
        _gate = checkpointSink is null ? null : new CheckpointGate();

        // A resumed run's history record already exists; later status and node writes must still work~
        _executionRecordReady = resumeFrom is not null;
        _startOptions = resumeFrom?.StartOptions ?? startOptions;
        _workflowInputs = resumeFrom is null ? inputs : new Dictionary<string, object?>(resumeFrom.Inputs);
        _serviceProvider = serviceProvider;
        _triggeredBy = string.IsNullOrWhiteSpace(_startOptions?.CallerId) ? "system" : _startOptions!.CallerId!;
        _variableWriteMode = _startOptions?.VariableWriteMode ?? VariableWriteMode.Execution;

        // Try to resolve the state store from DI (optional)
        _stateStore = serviceProvider.GetService(typeof(IExecutionStateStore)) as IExecutionStateStore;
        _executionHistoryRepository = serviceProvider.GetService(typeof(IExecutionHistoryRepository)) as IExecutionHistoryRepository;
        _lifecycleOptions = serviceProvider.GetService(typeof(ExecutorLifecycleOptions)) as ExecutorLifecycleOptions
            ?? ExecutorLifecycleOptions.Default;
        _variableStore = serviceProvider.GetService(typeof(IVariableStore)) as IVariableStore;
        _lifecycleHooks = serviceProvider.GetService(typeof(IActorLifecycleHooks)) as IActorLifecycleHooks
            ?? NullActorLifecycleHooks.Instance;

        // 🌱 V2 — seed from the workflow's declared variables, not just the run inputs. Without
        // this, declaring a variable had no runtime effect whatsoever. When a variable store is
        // registered, V3 re-resolves this at start with the stored layers underneath.
        _seededVariables = InitialVariables.Resolve(definition, _workflowInputs);

        // 🔒 §10.6 — what to hide before anything leaves the engine (history, logs, live events)~
        ExecutionSecrets.Set(executionId, SecretRedactor.For(definition, ToPairs(_seededVariables.Variables)));

        // Initialize the immutable execution context~ 🌱
        _context = WorkflowExecutionContext.Create(
            executionId: executionId,
            workflowId: definition.Id,
            workflowName: definition.Name,
            initialNodeIds: definition.Nodes.Select(n => n.Id),
            initialVariables: _seededVariables.Variables);

        // 🚑 §12.7 — before the graph is built: GetStartNodes (logged there) excludes these~
        _errorOnlyNodes = ErrorHandlerCore.ErrorOnlyNodes(_definition);

        // Build the execution graph from connections
        BuildExecutionGraph();

        _failureCore = new NodeFailureCore(
            // 🧯 Stage 7.8 — a region stage may opt into its source's error handling~
            getNode: nodeId => Workflow.Engine.Streaming.RegionErrorHandling.Effective(
                GetNodeDefinition(nodeId),
                id => FindStreamRegion(id)?.SourceNodeIds.FirstOrDefault(),
                GetNodeDefinition),
            workflowErrorHandling: _definition.ErrorHandling,
            tryHandleWithBoundary: TryHandleWithBoundary,
            retryAttempts: nodeId => _nodeRetryAttempts.GetValueOrDefault(nodeId, 0),
            scheduleRetry: ScheduleNodeRetry,
            continueAfterFailure: ContinueAfterNodeFailure,
            fail: (_, error) => FailWorkflow(error),
            log: _log,
            runErrorHandler: RunErrorHandler,
            executionId: _executionId);

        // 🚑 §12.7 — handler paths for UseErrorHandler run as sub-graphs of this executor~
        _errorHandlers = new ErrorHandlerCore(
            definition: _definition,
            executionId: _executionId,
            serviceProvider: _serviceProvider,
            spawnChild: (props, name) =>
            {
                var child = Context.ActorOf(props, name);
                Context.Watch(child);
                return child;
            },
            cancellationToken: () => _executionCts.Token,
            currentVariables: CurrentVariables,
            scopePath: () => ScopeStep.EmptyPath,
            outerOutputs: () => _nodeOutputs,
            log: _log);

        _constructs = new ConstructSpawnCore(
            definition: _definition,
            executionId: _executionId,
            serviceProvider: _serviceProvider,
            isSettled: nodeId => _completedNodes.Contains(nodeId) || _failedNodes.Contains(nodeId) || _skippedNodes.Contains(nodeId),
            isSkipped: nodeId => _skippedNodes.Contains(nodeId),
            markSkipped: nodeId => _skippedNodes = _skippedNodes.Add(nodeId),
            executeReadySuccessors: ExecuteReadySuccessors,
            setNodeOutputs: (nodeId, outputs) => _nodeOutputs[nodeId] = outputs,
            spawnChild: (props, name) =>
            {
                var child = Context.ActorOf(props, name);
                Context.Watch(child);
                return child;
            },
            cancellationToken: () => _executionCts.Token,
            currentVariables: CurrentVariables,
            initialContext: () =>
            {
                // Snapshot current variables/inputs as the initial context for condition evaluation
                var initialContext = new Dictionary<string, object?>(_workflowInputs);
                foreach (var (k, v) in _context.Variables)
                {
                    initialContext[k] = v;
                }

                return initialContext;
            },

            // Top level: constructs started here run inside nothing~
            scopePath: () => ScopeStep.EmptyPath,
            outerOutputs: () => NodeAncestry.Snapshot(_nodeOutputs),
            log: _log);

        // Set up message handlers
        Receive<StartExecution>(HandleStartExecution);
        Receive<NodeExecutionCompleted>(HandleNodeExecutionCompleted);
        Receive<EdgesDecided>(HandleEdgesDecided);
        Receive<NodeExecutionFailed>(HandleNodeExecutionFailed);
        Receive<GetWorkflowStatus>(HandleGetWorkflowStatus);
        Receive<GetProgress>(HandleGetProgress);
        Receive<CancelExecution>(HandleCancelExecution);
        Receive<PauseExecution>(HandlePauseExecution);
        Receive<ResumeExecution>(HandleResumeExecution);
        Receive<SaveExecutionSnapshot>(HandleSaveSnapshot);
        Receive<GetExecutionSnapshot>(HandleGetSnapshot);
        Receive<RetryNode>(HandleRetryNode);
        Receive<Terminated>(HandleTerminated);
        Receive<SubGraphCompleted>(HandleErrorHandlerCompleted);
        Receive<SubGraphFailed>(HandleErrorHandlerFailed);
        Receive<PersistenceExecutionCreated>(HandleExecutionRecordCreated);
        Receive<PersistenceNodeRecorded>(HandlePersistenceNodeRecorded);
        Receive<PersistenceExecutionStatusUpdated>(HandlePersistenceExecutionStatusUpdated);
        Receive<PersistenceSnapshotSaved>(HandlePersistenceSnapshotSaved);
        Receive<PersistenceVariableUpdatesSaved>(HandlePersistenceVariableUpdatesSaved);
        Receive<TerminalGraceElapsed>(_ =>
        {
            _graceElapsed = true;
            TryStopWhenDrained();
        });
        Receive<TerminalStopTimedOut>(_ => StopSelf("persistence acks timed out"));
        Receive<VariablesHydrated>(HandleVariablesHydrated);
        Receive<CheckpointFlush>(HandleCheckpointFlush);
        Receive<CheckpointSaved>(HandleCheckpointSaved);
        Receive<ResumeSecretsLoaded>(HandleResumeSecretsLoaded);

        // Phase 2.2.0b: Scope messages for loop and error boundary infrastructure~ 🔁🛡️
        Receive<PushLoopScope>(HandlePushLoopScope);
        Receive<PopLoopScope>(HandlePopLoopScope);
        Receive<PushErrorBoundary>(HandlePushErrorBoundary);
        Receive<PopErrorBoundary>(HandlePopErrorBoundary);

        // Phase 2.2.2: Loop execution messages~ 🔁✨
        Receive<NodeLoopExecutionRequested>(_constructs.Request);
        Receive<LoopCompleted>(HandleLoopCompleted);
        Receive<LoopFailed>(HandleLoopFailed);
        Receive<StreamRegionCompleted>(HandleStreamRegionCompleted);
        Receive<StreamRegionFailed>(HandleStreamRegionFailed);

        // Phase 2.2.3a: Parallel execution messages~ 🌐✨
        Receive<NodeParallelExecutionRequested>(_constructs.Request);
        Receive<ParallelCompleted>(HandleParallelCompleted);
        Receive<ParallelFailed>(HandleParallelFailed);

        // Phase 2.2.4: TryCatch execution messages~ 🛡️✨
        Receive<NodeTryCatchExecutionRequested>(_constructs.Request);
        Receive<TryCatchCompleted>(HandleTryCatchCompleted);
        Receive<TryCatchFailed>(HandleTryCatchFailed);

        // Database transaction structural execution messages~ 💼✨
        Receive<NodeTransactionExecutionRequested>(_constructs.Request);
        Receive<TransactionCompleted>(HandleTransactionCompleted);
        Receive<TransactionFailed>(HandleTransactionFailed);

        _log.Info(
            "🎬 WorkflowExecutor created for execution {ExecutionId}, workflow '{WorkflowName}' with {NodeCount} nodes",
            _executionId,
            _definition.Name,
            _definition.Nodes.Count);
    }

    /// <summary>
    /// Creates Props for spawning a WorkflowExecutor actor.
    /// Use this factory method for proper instantiation~ 💝.
    /// </summary>
    public static Props Props(
        Guid executionId,
        WorkflowDefinition definition,
        Dictionary<string, object?> inputs,
        IServiceProvider serviceProvider,
        ExecutionStartOptions? startOptions = null,
        IExecutionCheckpointSink? checkpointSink = null,
        ExecutionCheckpoint? resumeFrom = null,
        Func<Task<bool>>? stillOwned = null)
    {
        return Akka.Actor.Props.Create(
            () => new WorkflowExecutor(executionId, definition, inputs, serviceProvider, startOptions, checkpointSink, resumeFrom, stillOwned));
    }

    /// <summary>
    /// Configures the supervision strategy for child NodeExecutor actors.
    /// Provides resilient error handling with contextual directives per exception type~ 🛡️✨.
    /// </summary>
    /// <remarks>
    /// <para>
    /// CopilotNote: NodeExecutor failures are handled here at the WorkflowExecutor level.
    /// Transient errors (timeout, I/O) → Restart with backoff.
    /// Critical errors (invalid args) → Stop (no point retrying).
    /// Unknown errors → Escalate to WorkflowSupervisor. UwU 💖.
    /// </para>
    /// </remarks>
    /// <returns>The supervision strategy for child actors.</returns>
    protected override SupervisorStrategy SupervisorStrategy()
    {
        return new OneForOneStrategy(
            maxNrOfRetries: 3,
            withinTimeRange: TimeSpan.FromMinutes(1),
            localOnlyDecider: ex =>
            {
                // Helper to publish supervision event for observability~ 📡
                void PublishSupervisionEvent(string directive)
                {
                    var supervisionEvent = new SupervisionEvent(
                        ActorPath: Sender.Path.ToString(),
                        ExceptionType: ex.GetType().Name,
                        ExceptionMessage: ex.Message,
                        Directive: directive,
                        Timestamp: DateTimeOffset.UtcNow,
                        ExecutionId: LanguageExt.Option<Guid>.Some(_executionId));
                    Context.System.EventStream.Publish(supervisionEvent);
                }

                switch (ex)
                {
                    // Transient failures — restart the node executor~ 🔄
                    case TimeoutException:
                    case System.IO.IOException:
                        _log.Warning(
                            "⚠️ Transient failure in node executor: {ErrorType}. Restarting~ UwU",
                            ex.GetType().Name);
                        PublishSupervisionEvent("Restart");
                        return Directive.Restart;

                    // Critical failures — stop the node executor, no point retrying~ 💔
                    case InvalidOperationException:
                    case ArgumentException:
                        _log.Error(
                            ex,
                            "❌ Critical failure in node executor: {ErrorType}. Stopping actor.",
                            ex.GetType().Name);
                        PublishSupervisionEvent("Stop");
                        return Directive.Stop;

                    // Unknown failures — escalate to supervisor~ 🔥
                    default:
                        _log.Error(
                            ex,
                            "🔥 Unknown failure in node executor: {ErrorType}. Escalating...",
                            ex.GetType().Name);
                        PublishSupervisionEvent("Escalate");
                        return Directive.Escalate;
                }
            });
    }

    #region Graph Building 🔗

    /// <summary>
    /// Builds the execution graph (successors, predecessors, in-degrees) from workflow connections.
    /// This enables topological execution order and dependency tracking~ 🔗.
    /// </summary>
    private void BuildExecutionGraph()
    {
        // Initialize empty lists for all nodes
        foreach (var node in _definition.Nodes)
        {
            _nodeSuccessors[node.Id] = new List<string>();
            _nodePredecessors[node.Id] = new List<string>();
            _inDegree[node.Id] = 0;
        }

        // Build adjacency lists from connections
        foreach (var connection in _definition.Connections)
        {
            var source = connection.SourceNodeId;
            var target = connection.TargetNodeId;

            if (_nodeSuccessors.ContainsKey(source) && _nodePredecessors.ContainsKey(target))
            {
                if (!_nodeSuccessors[source].Contains(target))
                {
                    _nodeSuccessors[source].Add(target);
                }

                if (!_nodePredecessors[target].Contains(source))
                {
                    _nodePredecessors[target].Add(source);
                    _inDegree[target]++;
                }
            }
        }

        _log.Debug(
            "📊 Execution graph built: {ConnectionCount} connections, start nodes: {StartNodes}",
            _definition.Connections.Count,
            string.Join(", ", GetStartNodes()));

        // Phase 2.2.0a: Validate connection SourcePortNames against module schema declarations~ 🛡️
        ValidateConnectionPorts();

        // Phase 2.2.3-followup: wire up the shared dispatch core now that graph data is populated~ 🎯
        _dispatchCore = new DispatchCore(
            definition: _definition,
            nodeSuccessors: _nodeSuccessors,
            nodePredecessors: _nodePredecessors,
            isRunning: nodeId => _runningNodes.Contains(nodeId) || IsPendingStart(nodeId),
            isCompleted: nodeId => _completedNodes.Contains(nodeId),
            isFailed: nodeId => _failedNodes.Contains(nodeId),
            isSkipped: nodeId => _skippedNodes.Contains(nodeId),
            executeNode: ExecuteNode,
            markNodeSkipped: nodeId =>
            {
                _skippedNodes = _skippedNodes.Add(nodeId);
                TransitionNodeState(nodeId, NodeExecutionState.Skipped, DateTimeOffset.UtcNow);
                _log.Debug("⏭️ Skipping node {NodeId} (all incoming paths deactivated by port routing)", nodeId);
            },
            checkCompletionAfterSkipPropagation: () =>
            {
                if (IsWorkflowComplete())
                {
                    CompleteWorkflow();
                }
            },
            log: _log);
    }

    /// <summary>
    /// Validates that every connection's SourcePortName is declared in the source module's output schema.
    /// Errors are stored in <see cref="_portValidationErrors"/> and surfaced at execution start time~ 🛡️✨.
    /// </summary>
    /// <remarks>
    /// CopilotNote: Only validates if <see cref="IModuleRegistry"/> is registered in DI.
    /// If the module isn't found in the registry, the connection is skipped (runtime will fail anyway).
    /// This prevents typo port names from being silently ignored — fail fast, fail loud! UwU 💖.
    /// </remarks>
    private void ValidateConnectionPorts()
    {
        var registry = _serviceProvider.GetService(typeof(IModuleRegistry)) as IModuleRegistry;
        if (registry == null)
        {
            _log.Debug("⚠️ No IModuleRegistry found — skipping port name validation at load time");
            return;
        }

        var nodeModuleMap = _definition.Nodes.ToDictionary(n => n.Id, n => n.ModuleId);

        foreach (var connection in _definition.Connections)
        {
            if (!nodeModuleMap.TryGetValue(connection.SourceNodeId, out var moduleId))
            {
                continue;
            }

            var module = registry.GetModule(moduleId);
            if (module == null)
            {
                continue; // Not registered — runtime execution will catch this
            }

            var declaredOutputs = module.Schema.Outputs.Select(p => p.Name).ToHashSet();

            // Skip validation for modules with no declared outputs (dynamic-port modules like builtin.parallel)
            if (declaredOutputs.Count == 0)
            {
                continue;
            }

            // 🎚️ Merged-output nodes legitimately expose the single reserved 'output' port~
            if (connection.SourcePortName == OutputShaping.MergedPortName &&
                IsMergedOutputNode(connection.SourceNodeId))
            {
                continue;
            }

            if (!declaredOutputs.Contains(connection.SourcePortName))
            {
                _portValidationErrors.Add(
                    $"Connection from '{connection.SourceNodeId}' uses undeclared output port " +
                    $"'{connection.SourcePortName}' on module '{moduleId}'. " +
                    $"Declared ports: [{string.Join(", ", declaredOutputs)}]");
            }
        }
    }

    /// <summary>
    /// Gets nodes with no incoming connections (start nodes).
    /// These are executed first when the workflow starts~ 🚀.
    /// </summary>
    private IEnumerable<string> GetStartNodes()
    {
        // §12.7: an error handler with no incoming connections runs only when a failure routes to it~
        return _inDegree.Where(kv => kv.Value == 0 && !_errorOnlyNodes.Contains(kv.Key)).Select(kv => kv.Key);
    }

    /// <summary>
    /// Gets the node definition by ID.
    /// </summary>
    private NodeDefinition? GetNodeDefinition(string nodeId)
    {
        return _definition.Nodes.Find(n => n.Id == nodeId).Match(
            Some: n => n,
            None: () => null);
    }

    /// <summary>
    /// 🎚️ Whether the node opts into merged output shaping via the reserved
    /// <see cref="OutputShaping.PropertyName"/> property~.
    /// </summary>
    private bool IsMergedOutputNode(string nodeId)
    {
        var node = GetNodeDefinition(nodeId);
        if (node is null)
        {
            return false;
        }

        return node.Properties.Find(OutputShaping.PropertyName).Match(
            Some: v => v.ValueKind == System.Text.Json.JsonValueKind.String && OutputShaping.IsMerged(v.GetString()),
            None: () => false);
    }

    #endregion

    #region Execution Handlers 🎬

    /// <summary>
    /// Handles the StartExecution message.
    /// Initializes execution state and starts executing nodes with no dependencies~ 🎬.
    /// </summary>
    private void HandleStartExecution(StartExecution message)
    {
        if (_context.State != ExecutionState.Pending)
        {
            _log.Warning(
                "⚠️ Cannot start execution {ExecutionId} - already in state {State}",
                _executionId,
                _context.State);
            return;
        }

        // Phase 2.2.0a: Fail fast if port validation found errors at graph build time~ 🛡️
        if (_portValidationErrors.Count > 0)
        {
            var errorMsg = "Workflow port validation failed: " + string.Join("; ", _portValidationErrors);
            _log.Error("❌ {Error}", errorMsg);
            FailWorkflow(new InvalidOperationException(errorMsg));
            return;
        }

        if (_resumeFrom is not null)
        {
            StartResumed(_resumeFrom);
            return;
        }

        _log.Info("🚀 Starting workflow execution {ExecutionId}", _executionId);

        var now = DateTimeOffset.UtcNow;

        // Transition state: Pending → Running
        TransitionExecutionState(ExecutionState.Running, now, "Execution started");
        _context = _context with { StartTime = Option<DateTimeOffset>.Some(now) };
        _executionTimer.Start();
        _startedAt = now;

        // 🌍 V3 — load the global and workflow-scoped stores before any node runs, so
        // {{Variable.x}} can finally reach a value another workflow (or a previous run) set.
        // With no store registered this is a no-op and the start path is exactly as before.
        if (_variableStore is not null)
        {
            QueueHydrateVariables();
            return;
        }

        LogVariableWarnings();
        QueueCreateExecutionRecord(now);
    }

    /// <summary>
    /// Reads the global and workflow-scoped variable stores, then pipes the result back to self so
    /// the layering happens on the actor's own thread~ 🌍.
    /// </summary>
    private void QueueHydrateVariables()
    {
        var store = _variableStore!;
        var workflowId = _definition.Id;
        var catalog = _serviceProvider.GetService(typeof(ISecretVariableCatalog)) as ISecretVariableCatalog;

        Task.Run(
            async () =>
            {
                try
                {
                    var global = await store.GetAllVariablesAsync(VariableScope.Global).ConfigureAwait(false);
                    var scoped = await store.GetAllVariablesAsync(VariableScope.ForWorkflow(workflowId)).ConfigureAwait(false);

                    // 🔒 Plan 08 — stored variables marked secret are hidden in this run too~
                    var secretNames = new List<string>();
                    if (catalog is not null)
                    {
                        secretNames.AddRange(await catalog.SecretNamesAsync(VariableScope.Global).ConfigureAwait(false));
                        secretNames.AddRange(await catalog.SecretNamesAsync(VariableScope.ForWorkflow(workflowId)).ConfigureAwait(false));
                    }

                    return new VariablesHydrated(global, scoped, true) { StoredSecretNames = secretNames };
                }
                catch (Exception ex)
                {
                    return new VariablesHydrated(null, null, false, ex.Message);
                }
            }).PipeTo(Self);
    }

    private void HandleVariablesHydrated(VariablesHydrated message)
    {
        if (message.Success)
        {
            // Re-resolve with the stored layers underneath — a SeedOnly declaration now yields to
            // whatever a previous run persisted, while run inputs still win outright.
            _seededVariables = InitialVariables.Resolve(
                _definition,
                _workflowInputs,
                message.Global,
                message.WorkflowScoped);
            _context = _context with { Variables = _seededVariables.Variables };
            ExecutionSecrets.Set(_executionId, SecretRedactor.For(_definition, ToPairs(_seededVariables.Variables), message.StoredSecretNames));
        }
        else
        {
            // Non-fatal — but the operator must be able to tell "the store was unreachable" from
            // "the store was empty", because the two look identical from inside the workflow.
            _log.Warning(
                "⚠️ Could not load stored variables for execution {ExecutionId}: {Error}. Continuing with declared values and run inputs~",
                _executionId,
                message.Error ?? "unknown error");
        }

        LogVariableWarnings();
        QueueCreateExecutionRecord(_startedAt);
    }

    private void LogVariableWarnings()
    {
        foreach (var warning in _seededVariables.Warnings)
        {
            _log.Warning("⚠️ {Warning}", warning);
        }
    }

    private void HandleExecutionRecordCreated(PersistenceExecutionCreated message)
    {
        _executionRecordReady = message.Success;

        if (!message.Success)
        {
            _log.Warning(
                "⚠️ Failed to persist execution start record for {ExecutionId}: {Error}. Continuing with in-memory execution~",
                _executionId,
                message.Error ?? "unknown error");
        }

        StartInitialNodes();
        OnPersistenceAck();
    }

    private void StartInitialNodes()
    {
        if (_context.State != ExecutionState.Running)
        {
            return;
        }

        // 🚑 §12.7 — handler-only paths count as skipped unless a failure routes to them~
        foreach (var nodeId in _errorOnlyNodes)
        {
            _skippedNodes = _skippedNodes.Add(nodeId);
        }

        // Find and execute start nodes (nodes with no dependencies)
        var startNodes = GetStartNodes().ToList();

        if (startNodes.Count == 0)
        {
            // Edge case: workflow with no nodes or all nodes have dependencies (cycle)
            _log.Warning("⚠️ No start nodes found in workflow {ExecutionId}", _executionId);
            CompleteWorkflow();
            return;
        }

        _log.Info(
            "✨ Executing {StartNodeCount} start nodes: {StartNodes}",
            startNodes.Count,
            string.Join(", ", startNodes));

        foreach (var nodeId in startNodes)
        {
            ExecuteNode(nodeId);
        }
    }

    /// <summary>
    /// Executes a single node by creating a NodeExecutor actor and sending Execute message.
    /// Gathers inputs from workflow inputs and predecessor outputs~ ⚡.
    /// </summary>
    private void ExecuteNode(string nodeId)
    {
        // If paused, don't start new nodes~ ⏸️
        if (_isPaused)
        {
            _log.Debug("⏸️ Execution paused — deferring node {NodeId}", nodeId);
            _gate?.Defer(nodeId);
            return;
        }

        var nodeDef = GetNodeDefinition(nodeId);
        if (nodeDef == null)
        {
            _log.Error("❌ Node definition not found for node {NodeId}", nodeId);
            HandleNodeFailure(nodeId, new InvalidOperationException($"Node {nodeId} not found in definition"));
            return;
        }

        _log.Info("⚡ Executing node {NodeId} ({NodeName})", nodeId, nodeDef.Name);

        // 🌊 Phase 5.1.3 — a node inside a streaming region isn't dispatched on its own: the whole
        // region runs as one back-pressured pipeline. Reaching the region's source starts it;
        // reaching any other member means the region is already running (or about to), so there's
        // nothing to do here~
        if (FindStreamRegion(nodeId) is { } region)
        {
            var sourceNodeId = region.SourceNodeIds.FirstOrDefault();
            if (!string.Equals(sourceNodeId, nodeId, StringComparison.Ordinal))
            {
                _log.Debug(
                    "🌊 Node {NodeId} belongs to streaming region {RegionIndex}; it runs as part of that pipeline~",
                    nodeId,
                    region.Index);
                return;
            }

            if (GateNodeStart(nodeId))
            {
                return;
            }

            ExecuteStreamRegionNode(region, nodeId);
            return;
        }

        // With a checkpoint sink the node waits here until a checkpoint that lists it is saved~
        if (GateNodeStart(nodeId))
        {
            return;
        }

        // Gather inputs from workflow inputs and predecessor outputs
        var nodeInputs = GatherNodeInputs(nodeId);
        _nodeInputs[nodeId] = new Dictionary<string, object?>(nodeInputs);

        // Update context: node → Running with timing~ 🔄
        var now = DateTimeOffset.UtcNow;
        TransitionNodeState(nodeId, NodeExecutionState.Running, now);
        _context = _context.WithNodeStarted(nodeId, now);
        _runningNodes = _runningNodes.Add(nodeId);

        // Create NodeExecutor actor — pass _executionCts.Token for hierarchical cancellation (Phase 2.2.0b)~ 🔗
        var executorName = $"node-{nodeId.Replace(".", "-")}";
        var nodeActor = Context.ActorOf(
            NodeExecutor.Props(nodeId, nodeDef, nodeInputs, _executionId, _serviceProvider, _executionCts.Token),
            executorName);

        // Watch for termination
        Context.Watch(nodeActor);
        _nodeActors[nodeId] = nodeActor;

        // Send execute message (convert Dictionary to HashMap for immutability)
        var inputsHashMap = nodeInputs.ToHashMap();
        nodeActor.Tell(new Execute(
            nodeId,
            inputsHashMap,
            _executionId,
            _context.Variables,
            NodeAncestry.ViewFor(_definition, nodeId, _nodeOutputs)));
    }

    /// <summary>
    /// Gathers inputs for a node from workflow inputs and predecessor outputs.
    /// Follows connection mappings to route data correctly~ 📥.
    /// </summary>
    private Dictionary<string, object?> GatherNodeInputs(string nodeId)
    {
        var inputs = new Dictionary<string, object?>();

        // Start with workflow-level inputs
        foreach (var (key, value) in _workflowInputs)
        {
            inputs[key] = value;
        }

        // Get outputs from predecessor nodes via connections
        var incomingConnections = _definition.Connections
            .Where(c => c.TargetNodeId == nodeId)
            .ToList();

        _log.Debug(
            "📥 Gathering inputs for node {NodeId}: {WorkflowInputCount} workflow inputs, {ConnectionCount} incoming connections",
            nodeId,
            _workflowInputs.Count,
            incomingConnections.Count);

        // Phase 2.2.3b: collect ordered per-branch payloads for barrier nodes (FanInModule)~ 🪄
        // Each entry is the full source-node output dictionary, in declaration-order of connections.
        // Standard modules ignore this key; FanIn aggregates it into 'result' per its mode~
        var incomingBranches = new List<Dictionary<string, object?>>(incomingConnections.Count);

        // UX-F2: parallel per-branch metadata (source node + port), index-aligned with
        // __incomingBranches__ — lets FanIn's 'named' mode key branches by their source port~ 🏷️
        var incomingBranchMeta = new List<Dictionary<string, object?>>(incomingConnections.Count);

        foreach (var conn in incomingConnections)
        {
            // ⏭️ Plan 09 — a run-after edge only sequences: no port value, no src.* copies, no FanIn
            // branch (readiness and skip already went through _nodePredecessors)~
            if (conn.IsRunAfter)
            {
                continue;
            }

            // 🔀 Stage 7.2 — an edge whose condition was false (or lost on priority) carries nothing~
            if (_inactiveEdges.Contains(conn))
            {
                continue;
            }

            if (_nodeOutputs.TryGetValue(conn.SourceNodeId, out var sourceOutputs))
            {
                // Map source output port to target input port
                if (sourceOutputs.TryGetValue(conn.SourcePortName, out var outputValue))
                {
                    inputs[conn.TargetPortName] = outputValue;
                    _log.Debug(
                        "🔗 Data flow: {SourceNode}.{SourcePort} → {TargetNode}.{TargetPort}",
                        conn.SourceNodeId,
                        conn.SourcePortName,
                        nodeId,
                        conn.TargetPortName);
                }
                else
                {
                    _log.Warning(
                        "⚠️ Connection expects output '{SourcePort}' from node '{SourceNode}' but it was not produced",
                        conn.SourcePortName,
                        conn.SourceNodeId);
                }

                // Also copy all outputs with a prefix for flexibility
                foreach (var (key, value) in sourceOutputs)
                {
                    inputs[$"{conn.SourceNodeId}.{key}"] = value;
                }

                // Phase 2.2.3b: also append the per-connection payload snapshot for FanIn~ 🪄
                incomingBranches.Add(new Dictionary<string, object?>(sourceOutputs));
                incomingBranchMeta.Add(new Dictionary<string, object?>
                {
                    ["sourceNodeId"] = conn.SourceNodeId,
                    ["sourcePortName"] = conn.SourcePortName,
                });
            }
            else
            {
                _log.Warning(
                    "⚠️ No outputs available from predecessor node '{SourceNode}' for connection to '{TargetNode}'",
                    conn.SourceNodeId,
                    nodeId);

                // Predecessor was skipped — record an empty payload to preserve branch positions
                incomingBranches.Add(new Dictionary<string, object?>());
                incomingBranchMeta.Add(new Dictionary<string, object?>
                {
                    ["sourceNodeId"] = conn.SourceNodeId,
                    ["sourcePortName"] = conn.SourcePortName,
                });
            }
        }

        // Always expose the ordered branches collection — FanInModule reads this; everyone else ignores it~
        inputs["__incomingBranches__"] = incomingBranches;
        inputs["__incomingBranchMeta__"] = incomingBranchMeta;

        _log.Debug(
            "📦 Node {NodeId} will receive {InputCount} total inputs: [{InputKeys}]",
            nodeId,
            inputs.Count,
            string.Join(", ", inputs.Keys.Take(10)) + (inputs.Count > 10 ? "..." : ""));

        return inputs;
    }

    #endregion

    #region Node Completion/Failure Handlers ✅❌

    /// <summary>
    /// Handles NodeExecutionCompleted message.
    /// Marks node as complete, stores outputs, applies variable updates, and triggers successor nodes~ ✅.
    /// </summary>
    private void HandleNodeExecutionCompleted(NodeExecutionCompleted message)
    {
        if (DropIfTerminal(nameof(HandleNodeExecutionCompleted)))
        {
            return;
        }

        // 🔀 Stage 7.2 — conditional edges are decided before anything changes: a condition that
        // can't be evaluated is a failure of this node, so its On error setting applies. They're
        // evaluated off this thread (HandleEdgesDecided carries on); the node stays running meanwhile~
        if (EdgeRouting.IsConditional(_definition, message.NodeId))
        {
            DecideEdges(message);
            return;
        }

        CompleteNode(message, firedEdges: null);
    }

    /// <summary>🔀 A conditional node's edges are decided: fail the node, or complete it and route.</summary>
    private void HandleEdgesDecided(EdgesDecided message)
    {
        if (DropIfTerminal(nameof(HandleEdgesDecided)))
        {
            return;
        }

        var completed = message.Completed;
        if (message.Error is not null)
        {
            _log.Error("🔀 {Error}", message.Error.Message);
            HandleNodeExecutionFailed(new NodeExecutionFailed(completed.NodeId, message.Error, _executionId, completed.Duration));
            return;
        }

        CompleteNode(completed, message.Fired);
    }

    /// <summary>
    /// Marks the node complete, stores its outputs and variable writes, and starts its successors
    /// (only through <paramref name="firedEdges"/> when its edges are conditional)~ ✅.
    /// </summary>
    private void CompleteNode(NodeExecutionCompleted message, IReadOnlyList<ConnectionDefinition>? firedEdges)
    {
        var nodeId = message.NodeId;

        ErrorHandlerCounters.Reset(_executionId, nodeId); // §12.7: a success ends a failure streak

        _log.Info(
            "✅ Node {NodeId} completed in {Duration}ms",
            nodeId,
            message.Duration.TotalMilliseconds);

        var now = DateTimeOffset.UtcNow;

        // Update context: node → Completed with timing~ 🎉
        TransitionNodeState(nodeId, NodeExecutionState.Completed, now);
        _context = _context.WithNodeCompleted(nodeId, now, message.Duration);
        PublishTerminal(message with { Outputs = HashMap<string, object?>.Empty, VariableUpdates = null });

        // Apply variable updates from the module result, if any~ 💾
        if (message.VariableUpdates is { Count: > 0 } varUpdates)
        {
            ApplyVariableUpdates(nodeId, varUpdates);
        }

        _completedNodes = _completedNodes.Add(nodeId);
        _runningNodes = _runningNodes.Remove(nodeId);

        // 🎚️ UX — reserved 'outputMode' property: merged nodes emit one 'output' port with everything~
        var rawOutputs = message.Outputs
            .Select(kv => new KeyValuePair<string, object?>(kv.Key, kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        var shapedOutputs = IsMergedOutputNode(nodeId) ? OutputShaping.Merge(rawOutputs) : rawOutputs;

        _nodeOutputs[nodeId] = new Dictionary<string, object?>(shapedOutputs);

        var nodeStart = _context.NodeTimings.Find(nodeId)
            .Bind(t => t.StartTime)
            .IfNone(now.Add(-message.Duration));

        var nodeInputs = _nodeInputs.TryGetValue(nodeId, out var capturedInputs)
            ? new Dictionary<string, object?>(capturedInputs)
            : null;

        var nodeOutputs = new Dictionary<string, object?>(shapedOutputs);

        QueueRecordNodeExecution(new NodeExecutionRecord(
            ExecutionId: _executionId,
            NodeId: nodeId,
            State: NodeExecutionState.Completed,
            StartedAt: nodeStart,
            CompletedAt: now,
            Inputs: Secrets.Map(nodeInputs),
            Outputs: Secrets.Map(nodeOutputs),
            Duration: message.Duration,
            // Phase 2.2.0b: Stamp loop scope metadata if a loop is active~ 🔁
            LoopId: _loopContextStack.Count > 0 ? _loopContextStack.Peek().LoopId : null,
            LoopIteration: _loopContextStack.Count > 0 ? _loopContextStack.Peek().Iteration : null));

        // Clean up actor reference
        if (_nodeActors.TryGetValue(nodeId, out var actor))
        {
            Context.Unwatch(actor);
            Context.Stop(actor);
            _nodeActors.Remove(nodeId);
        }

        _nodeInputs.Remove(nodeId);

        // A construct is about to start: with a checkpoint sink, a checkpoint that says so is saved first~
        if (DeferConstructStart(message, firedEdges))
        {
            return;
        }

        AfterNodeCompleted(message, firedEdges);
    }

    /// <summary>What follows a node's completion: its construct starts, or the run completes, or its successors run~.</summary>
    private void AfterNodeCompleted(NodeExecutionCompleted message, IReadOnlyList<ConnectionDefinition>? firedEdges)
    {
        var nodeId = message.NodeId;

        // Database transaction structural nodes may have no body connections; detect them before
        // workflow completion so the transaction actor can emit committed/no-op outputs~ 💼
        if (_constructs.TryStartTransaction(nodeId))
        {
            return;
        }

        // Check if workflow is complete
        if (IsWorkflowComplete())
        {
            CompleteWorkflow();
            return;
        }

        // Phase 2.2.2 / 2.2.3a / 2.2.4: a loop, parallel or trycatch node spawns its construct actor
        // instead of routing successors directly — the construct drives its done-port activation~ 🔁🌐🛡️
        if (_constructs.TryStartOther(nodeId))
        {
            return;
        }

        // Find and execute successor nodes whose dependencies are now satisfied.
        // Pass activePorts for port-aware routing (Phase 2.2.0a)~ 🎯
        if (firedEdges is not null)
        {
            RouteVia(nodeId, firedEdges);
        }
        else
        {
            ExecuteReadySuccessors(nodeId, message.ActivePorts);
        }
    }

    /// <summary>
    /// 🔀 Stage 7.2 — works out which of the completed node's outgoing connections fire: the context
    /// is snapshotted here, the conditions run in a task, and <see cref="EdgesDecided"/> comes back.
    /// </summary>
    private void DecideEdges(NodeExecutionCompleted message)
    {
        var rawOutputs = message.Outputs
            .Select(kv => new KeyValuePair<string, object?>(kv.Key, kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        var outputs = IsMergedOutputNode(message.NodeId) ? OutputShaping.Merge(rawOutputs) : rawOutputs;

        var variables = ToPairs(_context.Variables).ToDictionary(kv => kv.Key, kv => kv.Value);
        foreach (var (name, value) in message.VariableUpdates ?? HashMap<string, object?>.Empty)
        {
            variables[name] = value; // the node's own writes count~
        }

        var condition = EdgeRouting.ConditionContext(_definition, message.NodeId, outputs, _serviceProvider, variables, _nodeOutputs);
        EdgeRouting.DecideInBackground(message, _definition, outputs, condition, Self, _executionCts.Token);
    }

    /// <summary>🔀 Stage 7.2 — routes by the connections that fired; the rest give their targets nothing.</summary>
    private void RouteVia(string nodeId, IReadOnlyList<ConnectionDefinition> fired)
    {
        foreach (var connection in _definition.Connections.Where(c => c.SourceNodeId == nodeId && !fired.Contains(c)))
        {
            _inactiveEdges.Add(connection);
        }

        _dispatchCore!.ExecuteReadySuccessorsVia(nodeId, fired);
    }

    /// <summary>
    /// Checks which successor nodes are ready to execute and starts them.
    /// Phase 2.2.0a: Port-aware routing — when <paramref name="activePorts"/> is non-empty,
    /// only activates successors reachable via those ports; deactivated branches are marked Skipped~ 🎯✨.
    /// </summary>
    /// <remarks>
    /// CopilotNote: Phase 2.2.3-followup — core logic lives in <see cref="DispatchCore"/>.
    /// This method is a thin wrapper kept for call-site readability inside this file~ 💖.
    /// </remarks>
    /// <param name="completedNodeId">The node that just completed.</param>
    /// <param name="activePorts">
    /// Which output ports to route through. Empty = fire all (legacy/default).
    /// CopilotNote: Backwards-compatible contract — modules that don't set ActivePorts
    /// (i.e. all Phase 1 modules) pass an empty Arr → all outgoing connections fire as before~ 💖.
    /// </param>
    private void ExecuteReadySuccessors(string completedNodeId, Arr<string> activePorts = default)
        => _dispatchCore!.ExecuteReadySuccessors(completedNodeId, activePorts);

    /// <summary>
    /// Attempts to fire a successor node if all its predecessors are satisfied
    /// (completed, failed-with-continue, or skipped)~ ✅.
    /// </summary>
    /// <remarks>
    /// CopilotNote: Phase 2.2.3-followup — delegates to <see cref="DispatchCore"/>~ 💖.
    /// </remarks>
    /// <param name="successorId">The candidate successor node ID.</param>
    private void TryFireSuccessor(string successorId)
        => _dispatchCore!.TryFireSuccessor(successorId);

    /// <summary>
    /// Marks a node as Skipped and recursively skips all downstream nodes whose only
    /// remaining path was through this node~ ⏭️✨.
    /// </summary>
    /// <remarks>
    /// CopilotNote: Phase 2.2.3-followup — delegates to <see cref="DispatchCore"/>.
    /// The <c>markNodeSkipped</c> callback injected at construction handles
    /// <c>TransitionNodeState</c> and set-mutation for this actor~ 🌸.
    /// </remarks>
    private void TrySkipNodeDownstream(string nodeId)
        => _dispatchCore!.TrySkipNodeDownstream(nodeId);

    /// <summary>
    /// Handles NodeExecutionFailed message.
    /// Implements error handling based on configuration (fail-fast, continue-on-error, retry)~ ⚠️.
    /// </summary>
    private void HandleNodeExecutionFailed(NodeExecutionFailed message)
    {
        if (DropIfTerminal(nameof(HandleNodeExecutionFailed)))
        {
            return;
        }

        var nodeId = message.NodeId;

        _log.Error(
            message.Error,
            "❌ Node {NodeId} failed after {Duration}ms: {Error}",
            nodeId,
            message.Duration.TotalMilliseconds,
            message.Error.Message);

        HandleNodeFailure(nodeId, message.Error);
    }

    /// <summary>
    /// Handles node failure with appropriate error handling strategy.
    /// </summary>
    private void HandleNodeFailure(string nodeId, Exception error)
    {
        if (DropIfTerminal(nameof(HandleNodeFailure)))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;

        // Update context: node → Failed~ 💔
        TransitionNodeState(nodeId, NodeExecutionState.Failed, now);
        _context = _context.WithNodeFailed(nodeId, now, _executionTimer.Elapsed);

        _failedNodes = _failedNodes.Add(nodeId);
        _runningNodes = _runningNodes.Remove(nodeId);

        var nodeStart = _context.NodeTimings.Find(nodeId)
            .Bind(t => t.StartTime)
            .IfNone(now);

        var nodeDuration = _context.NodeTimings.Find(nodeId)
            .Bind(t => t.Duration)
            .IfNone(_executionTimer.Elapsed);

        var nodeInputs = _nodeInputs.TryGetValue(nodeId, out var capturedInputs)
            ? new Dictionary<string, object?>(capturedInputs)
            : null;

        QueueRecordNodeExecution(new NodeExecutionRecord(
            ExecutionId: _executionId,
            NodeId: nodeId,
            State: NodeExecutionState.Failed,
            StartedAt: nodeStart,
            CompletedAt: now,
            Inputs: Secrets.Map(nodeInputs),
            Error: Secrets.Text(error.Message),
            Duration: nodeDuration,
            // Phase 2.2.0b: Stamp loop scope metadata if a loop is active~ 🔁
            LoopId: _loopContextStack.Count > 0 ? _loopContextStack.Peek().LoopId : null,
            LoopIteration: _loopContextStack.Count > 0 ? _loopContextStack.Peek().Iteration : null));

        // Clean up actor reference
        if (_nodeActors.TryGetValue(nodeId, out var actor))
        {
            Context.Unwatch(actor);
            Context.Stop(actor);
            _nodeActors.Remove(nodeId);
        }

        _nodeInputs.Remove(nodeId);

        PublishTerminal(new NodeExecutionFailed(nodeId, ExecutionSecrets.Error(Secrets, error), _executionId, nodeDuration));

        // §12.4: the boundary → retry / continue / fail decision is shared with SubGraphExecutor~ 🛡️
        _failureCore.Handle(nodeId, error);
    }

    /// <summary>
    /// <see cref="NodeFailureCore"/> callback for <see cref="ErrorBehavior.Continue"/>: treat the failed
    /// node as completed for routing so the workflow proceeds~ ⚡.
    /// </summary>
    /// <summary>
    /// 🚑 §12.7 <see cref="NodeFailureCore"/> callback: the failure is handled — skip the failed
    /// node's downstream and run its handler path; the run carries on~.
    /// </summary>
    private void RunErrorHandler(string nodeId, string handlerId, Exception error)
    {
        // Settled for completion (history keeps it Failed), but not a reason to fail the run~
        _failedNodes = _failedNodes.Remove(nodeId);
        _completedNodes = _completedNodes.Add(nodeId);
        // Start the handler BEFORE skipping downstream: skip propagation runs the completion check,
        // which must already see the handler path as running~
        _errorHandlers.Start(nodeId, handlerId, error);

        // 🧯 Stage 7.8 — for a region stage, what follows the region runs unless the stage skips it~
        if (_regionStops.Remove(nodeId, out var regionEnd))
        {
            ContinueAfterRegionStop(nodeId, regionEnd);
            return;
        }

        ExecuteReadySuccessors(nodeId, Arr.create(NoPortFires));
    }

    private void HandleErrorHandlerCompleted(SubGraphCompleted message)
    {
        if (!_errorHandlers.TryFinish(Sender, out var failedNodeId))
        {
            _log.Warning("⚠️ Unexpected SubGraphCompleted {SubGraphId} from {Sender}", message.SubGraphId, Sender);
            return;
        }

        Context.Unwatch(Sender);
        _log.Info("🚑 Error handler for node {NodeId} finished~", failedNodeId);
        ApplyConstructVariableUpdates(failedNodeId, message.VariableUpdates);
        if (IsWorkflowComplete())
        {
            CompleteWorkflow();
        }
    }

    private void HandleErrorHandlerFailed(SubGraphFailed message)
    {
        if (!_errorHandlers.TryFinish(Sender, out var failedNodeId))
        {
            _log.Warning("⚠️ Unexpected SubGraphFailed {SubGraphId} from {Sender}", message.SubGraphId, Sender);
            return;
        }

        Context.Unwatch(Sender);
        ApplyConstructVariableUpdates(failedNodeId, message.VariableUpdates);
        FailWorkflow(new InvalidOperationException(
            $"The error handler for node '{failedNodeId}' failed: {message.Error.Message}",
            message.Error));
    }

    private void ContinueAfterNodeFailure(string nodeId)
    {
        // Remove from failed set to avoid double-counting in IsWorkflowComplete~ 🔄
        _failedNodes = _failedNodes.Remove(nodeId);
        _completedNodes = _completedNodes.Add(nodeId);

        // 🧯 Stage 7.8 — a failed region stage carries on from the end of its region~
        if (_regionStops.Remove(nodeId, out var regionEnd))
        {
            ContinueAfterRegionStop(nodeId, regionEnd);
            return;
        }

        if (IsWorkflowComplete())
        {
            // Complete with partial success
            CompleteWorkflow();
        }
        else
        {
            ExecuteReadySuccessors(nodeId);
        }
    }

    /// <summary>
    /// <see cref="NodeFailureCore"/> callback for a retry: records the attempt, marks the node
    /// Retrying, schedules a <see cref="RetryNode"/> after the backoff delay and publishes
    /// <see cref="NodeRetrying"/>~ 🔄.
    /// </summary>
    private void ScheduleNodeRetry(NodeFailureCore.RetryDecision retry)
    {
        var nodeId = retry.NodeId;
        _lastNodeErrors[nodeId] = retry.Error;
        _nodeRetryAttempts[nodeId] = retry.Attempt;

        TransitionNodeState(nodeId, NodeExecutionState.Retrying, DateTimeOffset.UtcNow);

        // Non-blocking, idiomatic Akka.NET! ✨ Tracked so PostStop can cancel it (fixes AK1004)~ 🧹
        var retryMessage = new RetryNode(nodeId, _executionId, retry.Attempt, retry.MaxAttempts);
        var cancellable = Context.System.Scheduler.ScheduleTellOnceCancelable(
            delay: retry.Delay,
            receiver: Self,
            message: retryMessage,
            sender: Self);
        _pendingRetryCancellations[nodeId] = cancellable;

        // The attempt count should survive a crash in the delay~
        RequestCheckpointSave();

        // Publish NodeRetrying event for observability~ 📡
        var retryingEvent = new NodeRetrying(nodeId, _executionId, retry.Attempt, retry.MaxAttempts, retry.Error);
        Context.Parent.Tell(retryingEvent);
        Context.System.EventStream.Publish(retryingEvent);
    }

    #endregion

    #region Loop Scope & Error Boundary Handlers 🔁🛡️

    /// <summary>
    /// Pushes a new <see cref="LoopContext"/> onto the active loop scope stack~ 🔁✨
    /// </summary>
    /// <remarks>
    /// CopilotNote: Phase 2.2.0b — sent by LoopModule (2.2.2) before it starts an iteration sub-graph.
    /// The innermost loop context is always at the top of the stack~ 💖.
    /// </remarks>
    private void HandlePushLoopScope(PushLoopScope message)
    {
        _loopContextStack.Push(message.Context);
        _log.Debug(
            "🔁 Pushed loop scope '{LoopId}' (depth={Depth}, iter={Iter}) for execution {ExecutionId}",
            message.Context.LoopId,
            _loopContextStack.Count,
            message.Context.Iteration,
            _executionId);
    }

    /// <summary>
    /// Pops the innermost loop scope off the stack~ ⬆️✨
    /// </summary>
    /// <remarks>
    /// CopilotNote: Phase 2.2.0b — sanity-checks the LoopId against the top of the stack.
    /// Logs a warning (and still pops) if values don't match, to prevent stack corruption~ 🛡️.
    /// </remarks>
    private void HandlePopLoopScope(PopLoopScope message)
    {
        if (_loopContextStack.Count == 0)
        {
            _log.Warning("⚠️ PopLoopScope received for '{LoopId}' but loop scope stack is empty! (execution {ExecutionId})", message.LoopId, _executionId);
            return;
        }

        var top = _loopContextStack.Peek();
        if (top.LoopId != message.LoopId)
        {
            _log.Warning(
                "⚠️ PopLoopScope LoopId mismatch: expected '{Expected}' but got '{Got}' — popping anyway (execution {ExecutionId})",
                top.LoopId,
                message.LoopId,
                _executionId);
        }

        _loopContextStack.Pop();
        _log.Debug(
            "⬆️ Popped loop scope '{LoopId}' (remaining depth={Depth}) for execution {ExecutionId}",
            message.LoopId,
            _loopContextStack.Count,
            _executionId);
    }

    // ── Phase 2.2.2: Loop Execution ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Handles completion of all loop iterations — fires the <c>done</c> port successors~ ✅🔁.
    /// </summary>
    private void HandleLoopCompleted(LoopCompleted message)
    {
        if (DropIfTerminal(nameof(HandleLoopCompleted)))
        {
            return;
        }

        // §10.3: the body's variable writes become visible before anything downstream runs~ 💾
        ApplyConstructVariableUpdates(message.LoopNodeId, message.VariableUpdates);
        Context.Unwatch(Sender);

        _constructs.OnLoopCompleted(message, TryCompleteWorkflow);
    }

    /// <summary>
    /// 🌊 Phase 5.1.3 — the streaming regions in this workflow, detected once from connections and
    /// port schemas. <c>RegionId</c> on a node is a designer hint the engine deliberately ignores~ 🗺️.
    /// </summary>
    private IReadOnlyList<Workflow.Engine.Streaming.StreamRegion> StreamRegions
    {
        get
        {
            if (_streamRegions is not null)
            {
                return _streamRegions;
            }

            var registry = _serviceProvider.GetService(typeof(Workflow.Modules.Abstractions.IModuleRegistry))
                as Workflow.Modules.Abstractions.IModuleRegistry;
            _streamRegions = Workflow.Engine.Streaming.StreamRegionDetector.Regions(
                _definition,
                nodeId =>
                {
                    var node = GetNodeDefinition(nodeId);
                    // §9.4: detect regions from the version the node will actually run (pins included)~
                    return node is null ? null : Workflow.Modules.ModuleResolution.Resolve(registry, node).Module?.Schema;
                });

            if (_streamRegions.Count > 0)
            {
                _log.Info("🌊 Detected {RegionCount} streaming region(s) in this workflow", _streamRegions.Count);
            }

            return _streamRegions;
        }
    }

    /// <summary>Finds the streaming region a node belongs to, or null~ 🔎.</summary>
    private Workflow.Engine.Streaming.StreamRegion? FindStreamRegion(string nodeId)
        => StreamRegions.FirstOrDefault(r => r.NodeIds.Contains(nodeId, StringComparer.Ordinal));

    /// <summary>Spawns a <see cref="StreamRegionExecutor"/> for a region whose source was reached~ 🌊.</summary>
    private void ExecuteStreamRegionNode(Workflow.Engine.Streaming.StreamRegion region, string sourceNodeId)
    {
        var now = DateTimeOffset.UtcNow;

        // Every member is "running" for the region's lifetime — the monitor shows the whole
        // pipeline lighting up at once, which is what actually happens~ 📡
        // (A re-run after a failure starts from clean: earlier results don't count twice.)
        foreach (var memberId in region.NodeIds)
        {
            _completedNodes = _completedNodes.Remove(memberId);
            _skippedNodes = _skippedNodes.Remove(memberId);
            _failedNodes = _failedNodes.Remove(memberId);
            TransitionNodeState(memberId, NodeExecutionState.Running, now);
            _context = _context.WithNodeStarted(memberId, now);
            _runningNodes = _runningNodes.Add(memberId);
        }

        var inputs = GatherNodeInputs(sourceNodeId);
        _nodeInputs[sourceNodeId] = new Dictionary<string, object?>(inputs);

        var actor = Context.ActorOf(
            StreamRegionExecutor.Props(
                region,
                _definition,
                inputs,
                _context.Variables,
                _executionId,
                _serviceProvider,
                _executionCts.Token),
            $"stream-region-{region.Index}-{Guid.NewGuid():N}");

        Context.Watch(actor);
        actor.Tell(new ExecuteStreamRegion());
    }

    /// <summary>
    /// Handles a completed streaming region: every member node is marked complete, the terminal
    /// stage's outputs are stored under its node id, and ordinary port dispatch resumes~ 🌊✅.
    /// </summary>
    private void HandleStreamRegionCompleted(StreamRegionCompleted message)
    {
        if (DropIfTerminal(nameof(HandleStreamRegionCompleted)))
        {
            return;
        }

        Context.Unwatch(Sender);

        var now = DateTimeOffset.UtcNow;

        foreach (var nodeId in message.NodeIds)
        {
            _runningNodes = _runningNodes.Remove(nodeId);
            _completedNodes = _completedNodes.Add(nodeId);
            TransitionNodeState(nodeId, NodeExecutionState.Completed, now);

            // Per-stage item counts are the streaming equivalent of a node's outputs for
            // observability — cheap, and the only per-node number that means anything here~ 📊
            if (message.ItemCounts.TryGetValue(nodeId, out var itemCount))
            {
                var outputs = new Dictionary<string, object?> { ["itemCount"] = itemCount };

                // 🧯 Skipped items surface on the node's 'errors' output so a designer can wire a
                // stage's error path to a logger or dead-letter branch.
                if (message.ItemErrors?.TryGetValue(nodeId, out var errors) == true)
                {
                    outputs["errors"] = errors;
                    outputs["errorCount"] = (long)errors.Count;
                }

                _nodeOutputs[nodeId] = outputs;
            }
        }

        // The terminal stage's real outputs win over the item-count placeholder~
        _nodeOutputs[message.TerminalNodeId] = new Dictionary<string, object?>(message.Outputs);

        // 🧯 Stage 7.8 — every stage gets a history record, like a batch node~
        foreach (var nodeId in message.NodeIds)
        {
            RecordRegionStage(nodeId, NodeExecutionState.Completed, message.Duration, null);
        }

        // 📡 Each stage reports its completion like a batch node does (clients get NodeCompleted)~
        foreach (var nodeId in message.NodeIds)
        {
            PublishTerminal(new NodeExecutionCompleted(nodeId, HashMap<string, object?>.Empty, _executionId, message.Duration));
        }

        _log.Info(
            "🌊 Streaming region {RegionIndex} completed in {Duration}ms across {NodeCount} node(s)",
            message.RegionIndex,
            (long)message.Duration.TotalMilliseconds,
            message.NodeIds.Count);

        // 📡 Per-stage throughput for the monitor — published on the EventStream the 3.2 bridge
        // already forwards to SignalR, so no engine→API coupling is introduced here~
        var progressEvent = new StreamRegionProgress(
            _executionId,
            message.RegionIndex,
            message.ItemCounts,
            message.Duration,
            now);
        Context.Parent.Tell(progressEvent);
        Context.System.EventStream.Publish(progressEvent);

        if (IsWorkflowComplete())
        {
            CompleteWorkflow();
            return;
        }

        ExecuteReadySuccessors(message.TerminalNodeId);
    }

    /// <summary>
    /// Handles a failed streaming region — treated exactly like a node failure so retries, error
    /// handling and enclosing try/catch boundaries all behave as usual~ 🌊❌.
    /// </summary>
    private void HandleStreamRegionFailed(StreamRegionFailed message)
    {
        if (DropIfTerminal(nameof(HandleStreamRegionFailed)))
        {
            return;
        }

        Context.Unwatch(Sender);

        var now = DateTimeOffset.UtcNow;
        var failedNodeId = message.FailedNodeId;
        var order = message.ChainOrder.Count > 0 ? message.ChainOrder : message.NodeIds;
        var (before, after) = Workflow.Engine.Streaming.RegionErrorHandling.Around(order, failedNodeId);
        var elapsed = _context.NodeTimings.Find(failedNodeId).Bind(t => t.StartTime).Map(s => now - s).IfNone(TimeSpan.Zero);

        // 🧯 Stage 7.8 — stages before the failed one did their part: Completed, with their counts~
        foreach (var nodeId in before)
        {
            _runningNodes = _runningNodes.Remove(nodeId);
            _completedNodes = _completedNodes.Add(nodeId);
            TransitionNodeState(nodeId, NodeExecutionState.Completed, now);
            if (message.ItemCounts.TryGetValue(nodeId, out var itemCount))
            {
                _nodeOutputs[nodeId] = new Dictionary<string, object?> { ["itemCount"] = itemCount };
            }

            RecordRegionStage(nodeId, NodeExecutionState.Completed, elapsed, null);
        }

        // ...stages after it never got their items: Skipped, saying why~
        var reason = Workflow.Engine.Streaming.RegionErrorHandling.SkipReason(failedNodeId);
        foreach (var nodeId in after)
        {
            _runningNodes = _runningNodes.Remove(nodeId);
            if (!_completedNodes.Contains(nodeId) && !_skippedNodes.Contains(nodeId))
            {
                _skippedNodes = _skippedNodes.Add(nodeId);
                TransitionNodeState(nodeId, NodeExecutionState.Skipped, now);
                RecordRegionStage(nodeId, NodeExecutionState.Skipped, TimeSpan.Zero, reason);
            }
        }

        _log.Error(
            message.Error,
            "🌊 Streaming region {RegionIndex} failed at stage {NodeId}: {Error}",
            message.RegionIndex,
            failedNodeId,
            message.Error.Message);

        // Continue / an error handler carry on from the region's last stage; a per-item stage that
        // already retried the item in place doesn't get the region re-run on top~
        _regionStops[failedNodeId] = order[^1];
        if (message.ItemRetriesExhausted)
        {
            _nodeRetryAttempts[failedNodeId] = int.MaxValue / 2;
        }

        HandleNodeFailure(failedNodeId, message.Error);
    }

    /// <summary>
    /// 🧯 Stage 7.8 — after continue / an error handler on a failed region stage: the rest of the
    /// region can't run, so carry on from its last stage — running what follows (the default), or
    /// skipping it when the stage says so (<c>regionSkipWhatFollows</c>).
    /// </summary>
    private void ContinueAfterRegionStop(string failedNodeId, string regionEnd)
    {
        if (IsWorkflowComplete())
        {
            CompleteWorkflow();
            return;
        }

        if (Workflow.Engine.Streaming.RegionErrorHandling.Flag(GetNodeDefinition(failedNodeId), Workflow.Engine.Streaming.RegionErrorHandling.SkipWhatFollowsKey))
        {
            foreach (var successorId in _nodeSuccessors.GetValueOrDefault(regionEnd, new List<string>()))
            {
                _dispatchCore!.TrySkipNodeDownstream(successorId);
            }

            if (IsWorkflowComplete())
            {
                CompleteWorkflow();
            }

            return;
        }

        ExecuteReadySuccessors(regionEnd);
    }

    /// <summary>🧯 Stage 7.8 — a history record for a region stage (completed, or skipped with a reason).</summary>
    private void RecordRegionStage(string nodeId, NodeExecutionState state, TimeSpan duration, string? skipReason)
    {
        var now = DateTimeOffset.UtcNow;
        var outputs = _nodeOutputs.TryGetValue(nodeId, out var captured) ? new Dictionary<string, object?>(captured) : null;
        QueueRecordNodeExecution(new NodeExecutionRecord(
            ExecutionId: _executionId,
            NodeId: nodeId,
            State: state,
            StartedAt: now - duration,
            CompletedAt: now,
            Inputs: null,
            Outputs: Secrets.Map(outputs),
            Error: null,
            Duration: duration,
            LoopId: _loopContextStack.Count > 0 ? _loopContextStack.Peek().LoopId : null,
            LoopIteration: _loopContextStack.Count > 0 ? _loopContextStack.Peek().Iteration : null,
            Metadata: skipReason is null ? null : new Dictionary<string, object?> { [Workflow.Engine.Streaming.RegionErrorHandling.SkipReasonKey] = skipReason }));
    }

    /// <summary>
    /// Handles loop failure — routes via error boundary or fails the workflow~ ❌🔁.
    /// </summary>
    private void HandleLoopFailed(LoopFailed message)
    {
        if (DropIfTerminal(nameof(HandleLoopFailed)))
        {
            return;
        }

        // §10.3: the body's variable writes become visible before anything downstream runs~ 💾
        ApplyConstructVariableUpdates(message.LoopNodeId, message.VariableUpdates);

        var loopNodeId = message.LoopNodeId;
        _constructs.OnFailed(loopNodeId);
        Context.Unwatch(Sender);

        _log.Error(
            message.Error,
            "❌ Loop '{LoopNodeId}' failed: {Error}",
            loopNodeId, message.Error.Message);

        // Reuse the shared node failure path (error boundary + fail-fast)
        HandleNodeFailure(loopNodeId, message.Error);
    }

    // ── Phase 2.2.3a: Parallel Execution ─────────────────────────────────────────────────────────

    /// <summary>
    /// Handles successful completion of all parallel branches — fires the <c>done</c> port successors~ ✅🌐.
    /// </summary>
    private void HandleParallelCompleted(ParallelCompleted message)
    {
        if (DropIfTerminal(nameof(HandleParallelCompleted)))
        {
            return;
        }

        // §10.3: the body's variable writes become visible before anything downstream runs~ 💾
        ApplyConstructVariableUpdates(message.ParallelNodeId, message.VariableUpdates);
        Context.Unwatch(Sender);

        _constructs.OnParallelCompleted(message, TryCompleteWorkflow);
    }

    /// <summary>
    /// Handles parallel failure — routes via error boundary or fails the workflow~ ❌🌐.
    /// </summary>
    private void HandleParallelFailed(ParallelFailed message)
    {
        if (DropIfTerminal(nameof(HandleParallelFailed)))
        {
            return;
        }

        // §10.3: the body's variable writes become visible before anything downstream runs~ 💾
        ApplyConstructVariableUpdates(message.ParallelNodeId, message.VariableUpdates);

        var parallelNodeId = message.ParallelNodeId;
        _constructs.OnFailed(parallelNodeId);
        Context.Unwatch(Sender);

        _log.Error(
            message.Error,
            "❌ Parallel '{ParallelNodeId}' failed: {Error}",
            parallelNodeId, message.Error.Message);

        HandleNodeFailure(parallelNodeId, message.Error);
    }

    // ── Phase 2.2.4: TryCatch Execution ──────────────────────────────────────────────────────────

    /// <summary>
    /// Handles successful completion of a try/catch/finally sequence — fires the <c>done</c>
    /// port successors of the trycatch node~ ✅🛡️.
    /// </summary>
    private void HandleTryCatchCompleted(TryCatchCompleted message)
    {
        if (DropIfTerminal(nameof(HandleTryCatchCompleted)))
        {
            return;
        }

        // §10.3: the body's variable writes become visible before anything downstream runs~ 💾
        ApplyConstructVariableUpdates(message.TryCatchNodeId, message.VariableUpdates);
        Context.Unwatch(Sender);

        _constructs.OnTryCatchCompleted(message, TryCompleteWorkflow);
    }

    /// <summary>
    /// Handles TryCatch failure (rethrow path or unhandled failure) — routes via error boundary
    /// or fails the workflow~ ❌🛡️.
    /// </summary>
    private void HandleTryCatchFailed(TryCatchFailed message)
    {
        if (DropIfTerminal(nameof(HandleTryCatchFailed)))
        {
            return;
        }

        // §10.3: the body's variable writes become visible before anything downstream runs~ 💾
        ApplyConstructVariableUpdates(message.TryCatchNodeId, message.VariableUpdates);

        var tryCatchNodeId = message.TryCatchNodeId;
        _constructs.OnFailed(tryCatchNodeId);
        Context.Unwatch(Sender);

        _log.Error(
            message.Error,
            "❌ TryCatch '{TryCatchNodeId}' failed (rethrow path): {Error}",
            tryCatchNodeId, message.Error.Message);

        // Reuse the shared node failure path (outer error boundary + fail-fast)~
        HandleNodeFailure(tryCatchNodeId, message.Error);
    }

    // ── Database Transaction Execution ───────────────────────────────────────────────────────────

    /// <summary>
    /// Handles transaction completion — stores outputs and fires committed/rolledBack successors~ ✅💼.
    /// </summary>
    private void HandleTransactionCompleted(TransactionCompleted message)
    {
        if (DropIfTerminal(nameof(HandleTransactionCompleted)))
        {
            return;
        }

        // §10.3: the body's variable writes become visible before anything downstream runs~ 💾
        ApplyConstructVariableUpdates(message.TransactionNodeId, message.VariableUpdates);
        Context.Unwatch(Sender);

        _constructs.OnTransactionCompleted(message, TryCompleteWorkflow);
    }

    /// <summary>
    /// Handles transaction infrastructure failure — routes via the shared node failure path~ ❌💼.
    /// </summary>
    private void HandleTransactionFailed(TransactionFailed message)
    {
        if (DropIfTerminal(nameof(HandleTransactionFailed)))
        {
            return;
        }

        // §10.3: the body's variable writes become visible before anything downstream runs~ 💾
        ApplyConstructVariableUpdates(message.TransactionNodeId, message.VariableUpdates);

        var transactionNodeId = message.TransactionNodeId;
        _constructs.OnFailed(transactionNodeId);
        Context.Unwatch(Sender);

        _log.Error(
            message.Error,
            "❌ Transaction '{TransactionNodeId}' failed: {Error}",
            transactionNodeId, message.Error.Message);

        HandleNodeFailure(transactionNodeId, message.Error);
    }

    /// <summary>
    /// Pushes a new <see cref="ErrorBoundary"/> onto the active boundary stack~ 🛡️✨
    /// </summary>
    /// <remarks>
    /// CopilotNote: Phase 2.2.0b — sent by TryCatch module (2.2.4) when the try-body starts.
    /// HandleNodeFailure walks this stack before entering the default fail-fast path~ 💖.
    /// </remarks>
    private void HandlePushErrorBoundary(PushErrorBoundary message)
    {
        _boundaryStack.Push(message.Boundary);
        _log.Debug(
            "🛡️ Pushed error boundary '{BoundaryId}' (depth={Depth}) for execution {ExecutionId}",
            message.Boundary.BoundaryId,
            _boundaryStack.Count,
            _executionId);
    }

    /// <summary>
    /// Pops the innermost error boundary off the stack~ ⬆️✨
    /// </summary>
    /// <remarks>
    /// CopilotNote: Phase 2.2.0b — sanity-checks BoundaryId against the top of the stack.
    /// Logs a warning and still pops to avoid permanent stack corruption~ 🛡️.
    /// </remarks>
    private void HandlePopErrorBoundary(PopErrorBoundary message)
    {
        if (_boundaryStack.Count == 0)
        {
            _log.Warning("⚠️ PopErrorBoundary received for '{BoundaryId}' but boundary stack is empty! (execution {ExecutionId})", message.BoundaryId, _executionId);
            return;
        }

        var top = _boundaryStack.Peek();
        if (top.BoundaryId != message.BoundaryId)
        {
            _log.Warning(
                "⚠️ PopErrorBoundary BoundaryId mismatch: expected '{Expected}' but got '{Got}' — popping anyway (execution {ExecutionId})",
                top.BoundaryId,
                message.BoundaryId,
                _executionId);
        }

        _boundaryStack.Pop();
        _log.Debug(
            "⬆️ Popped error boundary '{BoundaryId}' (remaining depth={Depth}) for execution {ExecutionId}",
            message.BoundaryId,
            _boundaryStack.Count,
            _executionId);
    }

    /// <summary>
    /// Attempts to handle a node failure using the active error boundary stack~ 🛡️✨
    /// </summary>
    /// <param name="nodeId">The node that failed.</param>
    /// <param name="error">The exception that was thrown.</param>
    /// <returns>
    /// <see langword="true"/> if a boundary caught the failure and the node was routed to its
    /// <see cref="ErrorBoundary.CatchEntryNodeId"/>. The parent execution stays <c>Running</c>.
    /// <see langword="false"/> if no boundary matched — caller should use normal fail-fast path.
    /// </returns>
    /// <remarks>
    /// CopilotNote: Phase 2.2.0b — walks the boundary stack from innermost (top) outward.
    /// On a match, activates <c>CatchEntryNodeId</c> as a ready successor.
    /// Does NOT emit UpdateExecutionStatus(Failed) for the parent, preserving the regression-guard
    /// against double terminal writes (see 2.1.5 follow-up in the plan)~ 💖.
    /// </remarks>
    private bool TryHandleWithBoundary(string nodeId, Exception error)
    {
        if (_boundaryStack.Count == 0)
        {
            return false;
        }

        // Walk from innermost outward
        foreach (var boundary in _boundaryStack)
        {
            if (!boundary.Catches(error))
            {
                continue;
            }

            _log.Warning(
                "🛡️ Error boundary '{BoundaryId}' caught exception from node '{NodeId}': {Error}. Routing to catch handler~ ✨",
                boundary.BoundaryId,
                nodeId,
                error.Message);

            // Route to the catch entry node, if one is specified
            if (boundary.CatchEntryNodeId is { } catchNodeId)
            {
                // Treat the failing node as if it "completed" from a routing perspective —
                // mark it completed so the workflow completion counter is correct,
                // but it is already recorded as Failed above~ 🔄
                _failedNodes = _failedNodes.Remove(nodeId);
                _completedNodes = _completedNodes.Add(nodeId);

                // Fire the catch handler node if its predecessors are now satisfied
                TryFireSuccessor(catchNodeId);
            }

            // Route to finally node if one is specified (always runs for Phase 2.2.0b infra)
            if (boundary.FinallyEntryNodeId is { } finallyNodeId)
            {
                TryFireSuccessor(finallyNodeId);
            }

            return true;
        }

        return false;
    }

    #endregion

    #region Retry Handler 🔄

    /// <summary>
    /// Handles the <see cref="RetryNode"/> message.
    /// Re-creates the NodeExecutor child actor and re-sends Execute to retry the failed node~ 🔄✨.
    /// </summary>
    /// <remarks>
    /// CopilotNote: This handler is triggered by the scheduler after the backoff delay.
    /// We remove the old failed node from tracking, reset its state, and spin up a fresh
    /// NodeExecutor actor. The retry attempt is tracked for exponential backoff! UwU 💖.
    /// </remarks>
    private void HandleRetryNode(RetryNode message)
    {
        if (DropIfTerminal(nameof(HandleRetryNode)))
        {
            return;
        }

        var nodeId = message.NodeId;

        _log.Info(
            "🔄 Retrying node {NodeId} — attempt {Attempt}/{MaxAttempts}~ UwU",
            nodeId,
            message.Attempt,
            message.MaxAttempts);

        // Clean up the pending cancellation handle — this retry has fired~ 🧹
        _pendingRetryCancellations.Remove(nodeId);

        // Remove from failed set so it can run again
        _failedNodes = _failedNodes.Remove(nodeId);

        // Clean up any leftover actor ref
        if (_nodeActors.TryGetValue(nodeId, out var oldActor))
        {
            Context.Unwatch(oldActor);
            Context.Stop(oldActor);
            _nodeActors.Remove(nodeId);
        }

        // 🧯 Stage 7.8 — a region stage can't re-run alone: its region re-runs from the source~
        _regionStops.Remove(nodeId);
        if (FindStreamRegion(nodeId) is { } region
            && region.SourceNodeIds.FirstOrDefault() is { } sourceId
            && !string.Equals(sourceId, nodeId, StringComparison.Ordinal))
        {
            nodeId = sourceId;
        }

        // Re-execute the node — this will create a fresh NodeExecutor actor~ 🚀
        ExecuteNode(nodeId);
    }

    #endregion

    #region Pause / Resume Handlers ⏸️▶️

    /// <summary>
    /// Handles PauseExecution message.
    /// Currently running nodes finish, but no new nodes start~ ⏸️.
    /// </summary>
    private void HandlePauseExecution(PauseExecution message)
    {
        if (_context.State != ExecutionState.Running)
        {
            _log.Warning(
                "⚠️ Cannot pause execution {ExecutionId} - not in Running state (current: {State})",
                _executionId,
                _context.State);
            return;
        }

        _log.Info("⏸️ Pausing workflow execution {ExecutionId}", _executionId);
        _isPaused = true;

        var now = DateTimeOffset.UtcNow;
        TransitionExecutionState(ExecutionState.Paused, now, "Paused by user");

        var counts = _context.GetNodeStateCounts();
        Context.Parent.Tell(new ExecutionPaused(_executionId, counts.Completed, counts.Pending));

        // Save snapshot on pause for resumability~ 💾
        SaveSnapshotAsync();
    }

    /// <summary>
    /// Handles ResumeExecution message.
    /// Resumes execution from where it was paused, starting eligible nodes~ ▶️.
    /// </summary>
    private void HandleResumeExecution(ResumeExecution message)
    {
        if (_context.State != ExecutionState.Paused)
        {
            _log.Warning(
                "⚠️ Cannot resume execution {ExecutionId} - not in Paused state (current: {State})",
                _executionId,
                _context.State);
            return;
        }

        _log.Info("▶️ Resuming workflow execution {ExecutionId}", _executionId);
        _isPaused = false;

        var now = DateTimeOffset.UtcNow;
        TransitionExecutionState(ExecutionState.Running, now, "Resumed by user");

        Context.Parent.Tell(new ExecutionResumed(_executionId));

        // Kick off any nodes that were deferred during pause~ 🚀
        foreach (var nodeId in _definition.Nodes.Select(n => n.Id))
        {
            if (_runningNodes.Contains(nodeId) ||
                _completedNodes.Contains(nodeId) ||
                _failedNodes.Contains(nodeId))
            {
                continue;
            }

            // Check if all predecessors are complete or skipped (Phase 2.2.0a: skipped counts as satisfied)
            if (_nodePredecessors.TryGetValue(nodeId, out var predecessors))
            {
                if (predecessors.All(p => _completedNodes.Contains(p) || _skippedNodes.Contains(p)))
                {
                    ExecuteNode(nodeId);
                }
            }
        }

        // Nodes whose checkpoint was saved while paused start now~
        ReleaseClearedNodes();
    }

    #endregion

    #region Cancel Handler 🛑

    /// <summary>
    /// Handles CancelExecution message.
    /// Stops all running node actors and marks workflow as cancelled~ 🛑.
    /// </summary>
    private void HandleCancelExecution(CancelExecution message)
    {
        if (_context.State == ExecutionState.Completed ||
            _context.State == ExecutionState.Failed ||
            _context.State == ExecutionState.Cancelled)
        {
            _log.Warning(
                "⚠️ Cannot cancel execution {ExecutionId} - already in terminal state {State}",
                _executionId, _context.State);
            return;
        }

        _log.Info("🛑 Cancelling workflow execution {ExecutionId}", _executionId);

        var now = DateTimeOffset.UtcNow;

        // §12.3: cancel the execution token like Complete/FailWorkflow do. Every construct actor
        // (loop, parallel, try/catch, transaction, stream region) links its own token to this one, so
        // in-flight iterations/branches stop cooperatively (a transaction still rolls back) — no need
        // to Context.Stop them. Their late Completed/Failed replies are dropped by DropIfTerminal.
        _executionCts.Cancel();

        // Cancel all running nodes
        foreach (var (nodeId, actor) in _nodeActors.ToList())
        {
            _log.Debug("🛑 Cancelling node {NodeId}", nodeId);
            TransitionNodeState(nodeId, NodeExecutionState.Cancelled, now);
            _context = _context.WithNodeCancelled(nodeId);
            Context.Unwatch(actor);
            Context.Stop(actor);
        }

        _nodeActors.Clear();
        _runningNodes = LanguageExt.HashSet<string>.Empty;

        TransitionExecutionState(ExecutionState.Cancelled, now, "Cancelled by user");
        _context = _context with { EndTime = Option<DateTimeOffset>.Some(now) };
        _executionTimer.Stop();
        QueueUpdateExecutionStatus(ExecutionState.Cancelled, now, "Cancelled by user");

        // Save final snapshot~ 💾
        SaveSnapshotAsync();

        // Notify parent
        var partialOutputs = GatherWorkflowOutputs();
        var cancelled = new OperationCanceledException("Workflow execution was cancelled");
        Context.Parent.Tell(new WorkflowFailed(
            _executionId,
            cancelled,
            _executionTimer.Elapsed,
            partialOutputs.Count > 0
                ? Option<HashMap<string, object?>>.Some(partialOutputs.ToHashMap())
                : Option<HashMap<string, object?>>.None) { Cancelled = true });
        PublishTerminal(new WorkflowFailed(_executionId, ExecutionSecrets.Error(Secrets, cancelled), _executionTimer.Elapsed, Option<HashMap<string, object?>>.None) { Cancelled = true });
        StopWhenPersisted();
    }

    #endregion

    #region Status & Progress Handlers 📊

    /// <summary>
    /// Handles GetWorkflowStatus message.
    /// Returns current execution state and progress~ 📊.
    /// </summary>
    private void HandleGetWorkflowStatus(GetWorkflowStatus message)
    {
        var response = new WorkflowStatusResponse(
            _executionId,
            _context.State,
            _context.CalculateProgress(),
            _context.NodeStates,
            _context.StartTime.IfNone(DateTimeOffset.MinValue),
            _context.EndTime,
            _context.Error);

        Sender.Tell(response);
    }

    /// <summary>
    /// Handles GetProgress message.
    /// Returns detailed progress information~ 📈.
    /// </summary>
    private void HandleGetProgress(GetProgress message)
    {
        var currentNode = _runningNodes.HeadOrNone();
        var progress = new ProgressUpdate(
            _executionId,
            _context.CalculateProgress(),
            currentNode,
            _completedNodes.Count,
            _definition.Nodes.Count);

        Sender.Tell(progress);
    }

    #endregion

    #region Snapshot Handlers 💾

    /// <summary>
    /// Handles SaveExecutionSnapshot message — persists current context~ 💾.
    /// </summary>
    private void HandleSaveSnapshot(SaveExecutionSnapshot message)
    {
        SaveSnapshotAsync();
        Sender.Tell(new ExecutionSnapshotSaved(_executionId, DateTimeOffset.UtcNow));
    }

    /// <summary>
    /// Handles GetExecutionSnapshot message — returns the current context~ 📋.
    /// </summary>
    private void HandleGetSnapshot(GetExecutionSnapshot message)
    {
        Sender.Tell(new ExecutionSnapshotResponse(
            _executionId,
            Option<WorkflowExecutionContext>.Some(_context)));
    }

    /// <summary>
    /// Saves the current execution context to the state store asynchronously~ 💾.
    /// </summary>
    private void SaveSnapshotAsync()
    {
        if (_ownershipLost || (_stateStore == null && _executionHistoryRepository == null))
        {
            return;
        }

        var snapshot = _context;

        // 🔒 §10.6 — the history copy of the error hides secrets; the state-store snapshot stays
        // verbatim (resume needs it; storage at rest is out of scope, plan 03 Finding D)~
        // (IfNoneUnsafe: LanguageExt's Match throws when a branch returns null.)
        var historyError = Secrets.Text(snapshot.Error.IfNoneUnsafe((string?)null));

        _pendingPersistence++;
        Task.Run(
            async () =>
            {
                var errors = new List<string>();
                try
                {
                    if (!await StillOwnedAsync().ConfigureAwait(false))
                    {
                        return new PersistenceSnapshotSaved(false, NoLongerOwned);
                    }
                }
                catch (Exception ex)
                {
                    return new PersistenceSnapshotSaved(false, $"ownership check failed: {ex.Message}");
                }

                if (_executionHistoryRepository != null
                    && _executionRecordReady
                    && snapshot.EndTime.IsSome)
                {
                    try
                    {
                        await _executionHistoryRepository.UpdateExecutionStatusAsync(
                            _executionId,
                            snapshot.State,
                            snapshot.EndTime.Match(Some: x => (DateTimeOffset?)x, None: () => null),
                            historyError).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"execution history update failed: {ex.Message}");
                    }
                }

                if (_stateStore != null)
                {
                    try
                    {
                        await _stateStore.SaveSnapshotAsync(snapshot).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"snapshot store save failed: {ex.Message}");
                    }
                }

                return errors.Count == 0
                    ? new PersistenceSnapshotSaved(true)
                    : new PersistenceSnapshotSaved(false, string.Join(" | ", errors));
            }).PipeTo(Self);
    }

    #endregion

    #region Termination Handler 💀

    /// <summary>
    /// Handles Terminated message for child NodeExecutor actors.
    /// Cleans up tracking if unexpected termination~ 💔.
    /// </summary>
    private void HandleTerminated(Terminated message)
    {
        if (_ownershipLost)
        {
            return;
        }

        // §12.7: a handler path stopped without reporting~
        if (_errorHandlers.TryFinish(message.ActorRef, out var handledNodeId))
        {
            FailWorkflow(new InvalidOperationException($"The error handler for node '{handledNodeId}' stopped unexpectedly."));
            return;
        }

        var terminatedNodeId = _nodeActors
            .FirstOrDefault(kv => kv.Value.Equals(message.ActorRef))
            .Key;

        if (terminatedNodeId != null)
        {
            _log.Warning("💀 NodeExecutor terminated unexpectedly for node {NodeId}", terminatedNodeId);
            _nodeActors.Remove(terminatedNodeId);

            // If the node wasn't already marked as completed/failed, mark it as failed
            var currentState = _context.NodeStates
                .Find(terminatedNodeId);

            currentState.IfSome(state =>
            {
                if (state == NodeExecutionState.Running)
                {
                    HandleNodeFailure(terminatedNodeId, new Exception("Node executor terminated unexpectedly"));
                }
            });
        }
    }

    #endregion

    #region Workflow Completion / Failure 🎉💔

    /// <summary>
    /// Checks if the workflow execution is complete.
    /// Phase 2.2.0a: Skipped nodes count as terminal (port-aware routing may skip entire branches)~ ⏭️.
    /// </summary>
    private bool IsWorkflowComplete()
    {
        // All nodes must be in a terminal state (completed, failed-continue, or skipped),
        // AND no loop actors are still running iterations~ 🔁
        // A node in retry backoff sits in _failedNodes, so also wait for pending retries~ 🔄
        return _runningNodes.Count == 0 &&
               _gate?.HasPending != true &&
               _pendingRetryCancellations.Count == 0 &&
               _constructs.RunningCount == 0 &&
               _errorHandlers.RunningCount == 0 &&
               _completedNodes.Count + _failedNodes.Count + _skippedNodes.Count >= _definition.Nodes.Count;
    }

    /// <summary><see cref="ConstructSpawnCore"/> callback: completes the run if everything is done~ ✅.</summary>
    private bool TryCompleteWorkflow()
    {
        if (!IsWorkflowComplete())
        {
            return false;
        }

        CompleteWorkflow();
        return true;
    }

    /// <summary>
    /// Gathers final workflow outputs from completed end nodes.
    /// End nodes are nodes with no successors~ 📤.
    /// </summary>
    private Dictionary<string, object?> GatherWorkflowOutputs()
    {
        var outputs = new Dictionary<string, object?>();

        // Get outputs from end nodes (nodes with no successors)
        var endNodes = _nodeSuccessors
            .Where(kv => kv.Value.Count == 0)
            .Select(kv => kv.Key);

        foreach (var endNodeId in endNodes)
        {
            if (_nodeOutputs.TryGetValue(endNodeId, out var nodeOutputs))
            {
                foreach (var (key, value) in nodeOutputs)
                {
                    outputs[$"{endNodeId}.{key}"] = value;
                }
            }
        }

        return outputs;
    }

    /// <summary>
    /// Completes the workflow successfully.
    /// Gathers outputs and notifies parent~ 🎉.
    /// </summary>
    private void CompleteWorkflow()
    {
        // Guard against double-completion (port-aware skip propagation may call this concurrently)~ 🛡️
        if (_context.State == ExecutionState.Completed)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        _executionTimer.Stop();

        // Phase 2.2.0b: Cancel the execution CTS — no more nodes should start (cancels any in-flight too)~ 🔗
        _executionCts.Cancel();

        var outputs = GatherWorkflowOutputs().ToHashMap();

        TransitionExecutionState(ExecutionState.Completed, now, "All nodes completed");
        _context = _context with
        {
            EndTime = Option<DateTimeOffset>.Some(now),
            Outputs = outputs,
        };

        _log.Info(
            "🎉 Workflow execution {ExecutionId} completed in {Duration}ms ({CompletedNodes}/{TotalNodes} nodes)",
            _executionId,
            _executionTimer.ElapsedMilliseconds,
            _completedNodes.Count,
            _definition.Nodes.Count);

        QueueUpdateExecutionStatus(ExecutionState.Completed, now);

        // Save final snapshot~ 💾
        SaveSnapshotAsync();

        Context.Parent.Tell(new WorkflowCompleted(_executionId, outputs, _executionTimer.Elapsed));
        PublishTerminal(new WorkflowCompleted(_executionId, HashMap<string, object?>.Empty, _executionTimer.Elapsed));
        StopWhenPersisted();
    }

    /// <summary>
    /// Fails the workflow with an error.
    /// Stops all running nodes and notifies parent~ 💔.
    /// </summary>
    private void FailWorkflow(Exception error)
    {
        var now = DateTimeOffset.UtcNow;
        _executionTimer.Stop();

        // Phase 2.2.0b: Cancel the execution CTS so all child NodeExecutors receive the cancel signal~ 🛑
        _executionCts.Cancel();

        TransitionExecutionState(ExecutionState.Failed, now, $"Failed: {error.Message}");
        _context = _context with
        {
            EndTime = Option<DateTimeOffset>.Some(now),
            Error = Option<string>.Some(error.Message),
        };

        // Stop all running nodes
        foreach (var (nodeId, actor) in _nodeActors.ToList())
        {
            TransitionNodeState(nodeId, NodeExecutionState.Cancelled, now);
            _context = _context.WithNodeCancelled(nodeId);
            Context.Unwatch(actor);
            Context.Stop(actor);
        }

        _nodeActors.Clear();
        _runningNodes = LanguageExt.HashSet<string>.Empty;

        _log.Error(
            error,
            "💔 Workflow execution {ExecutionId} failed after {Duration}ms: {Error}",
            _executionId,
            _executionTimer.ElapsedMilliseconds,
            error.Message);

        QueueUpdateExecutionStatus(ExecutionState.Failed, now, error.Message);

        // Save final snapshot~ 💾
        SaveSnapshotAsync();

        var partialOutputs = GatherWorkflowOutputs();
        Context.Parent.Tell(new WorkflowFailed(
            _executionId,
            error,
            _executionTimer.Elapsed,
            partialOutputs.Count > 0
                ? Option<HashMap<string, object?>>.Some(partialOutputs.ToHashMap())
                : Option<HashMap<string, object?>>.None));
        PublishTerminal(new WorkflowFailed(_executionId, ExecutionSecrets.Error(Secrets, error), _executionTimer.Elapsed, Option<HashMap<string, object?>>.None));
        StopWhenPersisted();
    }

    /// <summary>
    /// §12.1: publishes a terminal or node-completion message to the <c>EventStream</c> so the
    /// real-time bridge (SignalR) hears it. Callers pass SLIM copies — outputs, partial outputs and
    /// variable updates stripped — so no possibly-secret values go on the stream (see 02 §10.6).
    /// </summary>
    private void PublishTerminal(IWorkflowMessage message) => Context.System.EventStream.Publish(message);

    /// <summary>🔒 §10.6 — this run's current redactor (secret names + the values seen so far).</summary>
    private SecretRedactor Secrets => ExecutionSecrets.For(_executionId);

    /// <summary>§12.7: an active-port name no connection uses — routes "skip every successor".</summary>
    private const string NoPortFires = "\u0000none";

    private static IEnumerable<KeyValuePair<string, object?>> ToPairs(HashMap<string, object?> map)
        => map.Select(kv => new KeyValuePair<string, object?>(kv.Key, kv.Value));

    /// <summary>
    /// Applies variable writes to the workflow context and persists them — for a top-level node's
    /// <c>VariableUpdates</c> and (§10.3) for the writes a construct body reports when it ends~ 💾.
    /// </summary>
    private void ApplyVariableUpdates(string sourceNodeId, HashMap<string, object?> updates)
    {
        foreach (var (name, value) in updates)
        {
            var secrets = ExecutionSecrets.Learn(_executionId, name, value);
            _log.Debug(
                "💾 Variable update from node {NodeId}: {VarName} = {VarValue}",
                sourceNodeId,
                name,
                secrets.IsSecretName(name) ? SecretRedactor.Mask : secrets.Value(value));
            _context = _context.WithVariable(name, value);
        }

        QueuePersistVariableUpdates(sourceNodeId, updates);
    }

    /// <summary>§10.3: applies the variable writes a construct body reported (no-op when none).</summary>
    private void ApplyConstructVariableUpdates(string constructNodeId, IReadOnlyDictionary<string, object?>? updates)
    {
        if (updates is { Count: > 0 })
        {
            ApplyVariableUpdates(constructNodeId, updates.Select(kv => (kv.Key, kv.Value)).ToHashMap());
        }
    }

    /// <summary>§10.3: the current workflow variables, as handed to a construct's body.</summary>
    private IReadOnlyDictionary<string, object?> CurrentVariables()
    {
        var variables = new Dictionary<string, object?>();
        foreach (var (name, value) in _context.Variables)
        {
            variables[name] = value;
        }

        return variables;
    }

    /// <summary>
    /// §12.3: once the run is Completed/Failed/Cancelled, late node/construct results and scheduled
    /// retries must not change it — e.g. a cancelled loop reporting <c>LoopFailed</c> would otherwise
    /// turn Cancelled into Failed, and a late <c>LoopCompleted</c> would start post-loop nodes.
    /// </summary>
    /// <returns><c>true</c> when the message should be ignored.</returns>
    private bool DropIfTerminal(string handler)
    {
        if (_ownershipLost)
        {
            return true;
        }

        if (_context.State is not (ExecutionState.Completed or ExecutionState.Failed or ExecutionState.Cancelled))
        {
            return false;
        }

        _log.Debug(
            "⏭️ Ignoring {Handler} for execution {ExecutionId} — already {State}",
            handler,
            _executionId,
            _context.State);
        return true;
    }

    /// <summary>
    /// §12.2: the run is terminal (Completed/Failed/Cancelled), so this executor stops itself once its
    /// queued persistence writes are acknowledged — so a status query after <c>Terminated</c> finds the
    /// final state in history — and the <see cref="ExecutorLifecycleOptions.TerminalGracePeriod"/> has
    /// passed. Never called for Paused (resumable). A fallback timer stops it anyway if an ack never
    /// arrives.
    /// </summary>
    private void StopWhenPersisted()
    {
        if (_stopWhenDrained)
        {
            return;
        }

        _stopWhenDrained = true;
        var grace = _lifecycleOptions.TerminalGracePeriod;
        if (grace <= TimeSpan.Zero)
        {
            _graceElapsed = true;
        }
        else
        {
            Context.System.Scheduler.ScheduleTellOnce(grace, Self, TerminalGraceElapsed.Instance, Self);
        }

        Context.System.Scheduler.ScheduleTellOnce(
            (grace > TimeSpan.Zero ? grace : TimeSpan.Zero) + _lifecycleOptions.PersistenceAckTimeout,
            Self,
            TerminalStopTimedOut.Instance,
            Self);
        TryStopWhenDrained();
    }

    private void OnPersistenceAck()
    {
        _pendingPersistence--;
        TryStopWhenDrained();
    }

    private void TryStopWhenDrained()
    {
        // The end of the run was announced before it was saved. Say when the writes are done too, so a node that
        // is shutting down doesn't go while history still shows the run as unfinished.
        if (_stopWhenDrained && !_endRecorded && _pendingPersistence <= 0)
        {
            _endRecorded = true;
            if (_stillOwned is not null)
            {
                Context.Parent.Tell(new ExecutionEndRecorded(_executionId));
            }
        }

        if (_stopWhenDrained && _graceElapsed && _pendingPersistence <= 0)
        {
            StopSelf("persistence drained");
        }
    }

    private void StopSelf(string reason)
    {
        _log.Debug("🛑 Stopping executor for {ExecutionId} after terminal state ({Reason})", _executionId, reason);
        Context.Stop(Self);
    }

    #endregion

    #region State Transition & Event Publishing 📡

    /// <summary>
    /// Transitions the workflow execution state, publishes change events, and
    /// updates the immutable context. The single source of truth for state changes~ 🔄✨.
    /// </summary>
    /// <param name="newState">The target state.</param>
    /// <param name="timestamp">When the transition occurred.</param>
    /// <param name="reason">Human-readable reason for the transition.</param>
    private void TransitionExecutionState(
        ExecutionState newState,
        DateTimeOffset timestamp,
        string? reason = null)
    {
        var oldState = _context.State;
        if (oldState == newState)
        {
            return; // No-op for same-state transitions
        }

        _context = _context.WithState(newState, timestamp, reason);

        // Publish state change event to parent and EventStream~ 📡
        var stateChangeEvent = new ExecutionStateChanged(_executionId, oldState, newState, timestamp);
        Context.Parent.Tell(stateChangeEvent);
        Context.System.EventStream.Publish(stateChangeEvent);

        _log.Info(
            "📊 Execution {ExecutionId} state: {OldState} → {NewState} ({Reason})",
            _executionId,
            oldState,
            newState,
            reason ?? "no reason");
    }

    /// <summary>
    /// Transitions a node's execution state and publishes a change event~ 🧩.
    /// </summary>
    /// <param name="nodeId">The node being transitioned.</param>
    /// <param name="newState">The target node state.</param>
    /// <param name="timestamp">When the transition occurred.</param>
    private void TransitionNodeState(
        string nodeId,
        NodeExecutionState newState,
        DateTimeOffset timestamp)
    {
        var oldState = _context.NodeStates
            .Find(nodeId)
            .IfNone(NodeExecutionState.Pending);

        if (oldState == newState)
        {
            return; // No-op for same-state transitions
        }

        _context = _context.WithNodeState(nodeId, newState);

        // Publish node state change event~ 📡
        var nodeStateChangeEvent = new NodeStateChanged(nodeId, _executionId, oldState, newState, timestamp);
        Context.Parent.Tell(nodeStateChangeEvent);
        Context.System.EventStream.Publish(nodeStateChangeEvent);

        _log.Debug(
            "🧩 Node {NodeId} state: {OldState} → {NewState}",
            nodeId,
            oldState,
            newState);
    }

    #endregion

    #region Lifecycle 🌸👋🔄

    /// <summary>
    /// Lifecycle hook called when the actor is starting for the first time.
    /// Validates dependencies and logs initialization details~ 🌸✨.
    /// </summary>
    /// <remarks>
    /// CopilotNote: PreStart is the earliest point where <c>Context</c> is available.
    /// We use it to verify the state store is reachable and log the execution graph
    /// summary. This runs BEFORE any message is processed! UwU 💖.
    /// </remarks>
    protected override void PreStart()
    {
        base.PreStart();

        _log.Info(
            "🌸 WorkflowExecutor initializing for execution {ExecutionId} (workflow: '{WorkflowName}', nodes: {NodeCount}, connections: {ConnectionCount})",
            _executionId,
            _definition.Name,
            _definition.Nodes.Count,
            _definition.Connections.Count);

        if (_stateStore != null)
        {
            _log.Debug("💾 State store available: {StoreType}", _stateStore.GetType().Name);
        }
        else
        {
            _log.Debug("⚠️ No state store registered — snapshots will be skipped");
        }

        if (_executionHistoryRepository != null)
        {
            _log.Debug("📊 Execution history repository available: {RepositoryType}", _executionHistoryRepository.GetType().Name);
        }
        else
        {
            _log.Debug("⚠️ No execution history repository registered — persistence integration disabled");
        }

        _lifecycleHooks.OnPreStart(CreateLifecycleContext());
    }

    /// <summary>
    /// Lifecycle hook called before the actor restarts due to a supervision directive.
    /// Preserves child NodeExecutor actors and saves a snapshot for recovery~ 🔄✨.
    /// </summary>
    /// <remarks>
    /// <para>
    /// CopilotNote: We do NOT call <c>base.PreRestart</c> because that would stop
    /// all child NodeExecutor actors. Instead, we let running node actors survive
    /// the restart so we can re-track them in <see cref="PostRestart"/>. We also
    /// save a snapshot to allow state recovery. Kawaii resilience! 💕.
    /// </para>
    /// </remarks>
    /// <param name="reason">The exception that caused the restart.</param>
    /// <param name="message">The message being processed when the failure occurred.</param>
    protected override void PreRestart(Exception reason, object message)
    {
        // Mark that we're restarting so PostStop doesn't do full cleanup~ 🔄
        _isRestarting = true;

        _log.Warning(
            "🔄 WorkflowExecutor restarting for execution {ExecutionId} due to: {Error}. " +
            "Preserving {RunningCount} running node(s) and {ActorCount} actor ref(s)~ UwU",
            _executionId,
            reason.Message,
            _runningNodes.Count,
            _nodeActors.Count);

        _lifecycleHooks.OnPreRestart(CreateLifecycleContext(), reason, message);

        // Save a snapshot before restart so state can be recovered~ 💾
        SaveSnapshotAsync();

        // Do NOT call base.PreRestart — that would stop all child NodeExecutor actors!
        // We want them to survive the executor restart so work isn't lost~ 💖
        // Only call PostStop for our own cleanup (timer etc.)
        PostStop();
    }

    /// <summary>
    /// Lifecycle hook called after the actor restarts.
    /// Rebuilds node actor tracking from surviving children and restores state from snapshot~ 🌸✨.
    /// </summary>
    /// <remarks>
    /// <para>
    /// CopilotNote: After restart, the constructor runs again (re-initializing fields to defaults),
    /// but child actors may still be alive! We iterate <c>Context.GetChildren()</c> to
    /// rebuild the <c>_nodeActors</c> dictionary, and restore execution sets from the
    /// context's <c>NodeStates</c>. Sugoi recovery pattern! 💕.
    /// </para>
    /// </remarks>
    /// <param name="reason">The exception that caused the restart.</param>
    protected override void PostRestart(Exception reason)
    {
        base.PostRestart(reason);

        // We're done restarting — clear the flag~ 🌸
        _isRestarting = false;

        _log.Info(
            "🌸 WorkflowExecutor restarted for execution {ExecutionId}. Rebuilding node tracking...",
            _executionId);

        // Rebuild _nodeActors from surviving children~ 🔄
        foreach (var child in Context.GetChildren())
        {
            var name = child.Path.Name;
            if (name.StartsWith("node-"))
            {
                // Extract nodeId from actor name (format: "node-{nodeId}" where dots were replaced with dashes)
                var nodeId = name.Substring("node-".Length).Replace("-", ".");
                _nodeActors[nodeId] = child;
                Context.Watch(child);
                _log.Debug("🔄 Re-tracked surviving node actor: {NodeId}", nodeId);
            }
        }

        // Rebuild running/completed/failed/skipped sets from the context's NodeStates~ 📊
        foreach (var (nodeId, state) in _context.NodeStates)
        {
            switch (state)
            {
                case NodeExecutionState.Running:
                case NodeExecutionState.Retrying:
                    _runningNodes = _runningNodes.Add(nodeId);
                    break;
                case NodeExecutionState.Completed:
                    _completedNodes = _completedNodes.Add(nodeId);
                    break;
                case NodeExecutionState.Failed:
                    _failedNodes = _failedNodes.Add(nodeId);
                    break;
                case NodeExecutionState.Skipped:
                    // Phase 2.2.0a: restore skipped nodes from snapshot~ ⏭️
                    _skippedNodes = _skippedNodes.Add(nodeId);
                    break;
            }
        }

        // Restart the execution timer if we're still running~ ⏱️
        if (_context.State == ExecutionState.Running && !_executionTimer.IsRunning)
        {
            _executionTimer.Start();
        }

        _log.Info(
            "✅ WorkflowExecutor recovery complete for execution {ExecutionId}. " +
            "Re-tracked {ActorCount} node actor(s), {RunningCount} running, " +
            "{CompletedCount} completed, {FailedCount} failed~ 🎉",
            _executionId,
            _nodeActors.Count,
            _runningNodes.Count,
            _completedNodes.Count,
            _failedNodes.Count);

        _lifecycleHooks.OnPostRestart(CreateLifecycleContext(), reason);
    }

    /// <summary>
    /// Lifecycle hook called when the actor is stopping.
    /// Cancels pending retry timers, cleans up running nodes (on true shutdown only),
    /// saves a final snapshot, and disposes resources~ 👋🧹.
    /// </summary>
    /// <remarks>
    /// <para>
    /// CopilotNote: PostStop is called in two scenarios:
    /// 1. **True shutdown** — actor is being permanently stopped. We cancel all pending
    ///    retries, stop running node actors, and save a final snapshot.
    /// 2. **During restart** — called by PreRestart (we set <c>_isRestarting = true</c>).
    ///    We skip node cleanup since PreRestart preserves children for recovery.
    ///    Only timer + retry cancellation happens.
    /// </para>
    /// <para>
    /// The <c>_pendingRetryCancellations</c> are ALWAYS cancelled regardless of restart/stop,
    /// because scheduled messages targeting the old actor ref would be pointless. UwU 💖.
    /// </para>
    /// </remarks>
    protected override void PostStop()
    {
        _executionTimer.Stop();
        ExecutionSecrets.Remove(_executionId);
        ErrorHandlerCounters.Remove(_executionId);

        // 🧹 Cancel all pending scheduled retry messages to prevent memory leaks (AK1004 fix)
        if (_pendingRetryCancellations.Count > 0)
        {
            _log.Debug(
                "🧹 Cancelling {PendingRetryCount} pending retry timer(s) for execution {ExecutionId}",
                _pendingRetryCancellations.Count,
                _executionId);

            foreach (var (nodeId, cancellable) in _pendingRetryCancellations)
            {
                cancellable.Cancel();
                _log.Debug("🧹 Cancelled pending retry for node {NodeId}", nodeId);
            }

            _pendingRetryCancellations.Clear();
        }

        if (!_isRestarting)
        {
            // True shutdown — clean up running node actors~ 🛑
            if (_nodeActors.Count > 0)
            {
                _log.Info(
                    "🛑 True shutdown: stopping {ActorCount} remaining node actor(s) for execution {ExecutionId}",
                    _nodeActors.Count,
                    _executionId);

                foreach (var (nodeId, actor) in _nodeActors.ToList())
                {
                    Context.Unwatch(actor);
                    Context.Stop(actor);
                }

                _nodeActors.Clear();
                _runningNodes = LanguageExt.HashSet<string>.Empty;
            }

            // Save final snapshot if we're in a non-terminal state (unexpected stop)~ 💾
            if (_context.State == ExecutionState.Running ||
                _context.State == ExecutionState.Paused)
            {
                _log.Warning(
                    "⚠️ WorkflowExecutor stopping while still in {State} state for execution {ExecutionId}. Saving snapshot...",
                    _context.State,
                    _executionId);
                SaveSnapshotAsync();
            }
        }

        _log.Info(
            "👋 WorkflowExecutor stopping for execution {ExecutionId} (state: {State}, " +
            "completed: {CompletedCount}/{TotalNodes} nodes, restart: {IsRestarting})",
            _executionId,
            _context.State,
            _completedNodes.Count,
            _definition.Nodes.Count,
            _isRestarting);

        _lifecycleHooks.OnPostStop(CreateLifecycleContext());

        // Phase 2.2.0b: Dispose execution CTS to release token registrations~ 🧹
        _executionCts.Dispose();

        base.PostStop();
    }

    #endregion

    #region Lifecycle Helpers 🌸

    /// <summary>
    /// Creates an <see cref="ActorLifecycleContext"/> for passing to lifecycle hooks~ 🌸.
    /// </summary>
    /// <returns>A context describing this actor instance.</returns>
    private ActorLifecycleContext CreateLifecycleContext()
    {
        return new ActorLifecycleContext(
            ActorPath: Self.Path.ToString(),
            ActorType: nameof(WorkflowExecutor),
            Services: _serviceProvider);
    }

    // A node that was frozen or cut off can wake up after another node took its run over. Whatever it still writes
    // about the run must not overwrite what the new owner wrote, so ask first. Always true without clustering.
    private async Task<bool> StillOwnedAsync() => _stillOwned is null || await _stillOwned().ConfigureAwait(false);

    private void QueueCreateExecutionRecord(DateTimeOffset startedAt)
    {
        _pendingPersistence++;
        if (_executionHistoryRepository == null)
        {
            Self.Tell(new PersistenceExecutionCreated(true));
            return;
        }

        var inputsCopy = Secrets.Map(new Dictionary<string, object?>(_workflowInputs));

        Task.Run(
            async () =>
            {
                try
                {
                    await _executionHistoryRepository.CreateExecutionAsync(new ExecutionRecord(
                        ExecutionId: _executionId,
                        WorkflowId: _definition.Id,
                        State: ExecutionState.Running,
                        StartedAt: startedAt,
                        Inputs: inputsCopy,
                        TriggeredBy: _triggeredBy,
                        WorkflowRevision: _definition.Revision)).ConfigureAwait(false);

                    return new PersistenceExecutionCreated(true);
                }
                catch (Exception ex)
                {
                    return new PersistenceExecutionCreated(false, ex.Message);
                }
            }).PipeTo(Self);
    }

    private void QueueRecordNodeExecution(NodeExecutionRecord nodeRecord)
    {
        if (_executionHistoryRepository == null || !_executionRecordReady)
        {
            return;
        }

        _pendingPersistence++;
        Task.Run(
            async () =>
            {
                try
                {
                    await _executionHistoryRepository.RecordNodeExecutionAsync(nodeRecord).ConfigureAwait(false);
                    return new PersistenceNodeRecorded(nodeRecord.NodeId, true);
                }
                catch (Exception ex)
                {
                    return new PersistenceNodeRecorded(nodeRecord.NodeId, false, ex.Message);
                }
            }).PipeTo(Self);
    }

    private void QueuePersistVariableUpdates(string nodeId, HashMap<string, object?> updates)
    {
        if (_variableStore == null)
        {
            return;
        }

        var updatesCopy = updates
            .Select(kv => new KeyValuePair<string, object?>(kv.Key, kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        // 🔒 §10.6 — the run's own write records are for reading back, so hide secrets there. The
        // workflow scope ("Save for future runs") is storage at rest and keeps the real value
        // (plan 03 Finding D, pivot option "names + values, plus at rest")~
        var secrets = Secrets;
        var executionCopy = updatesCopy.ToDictionary(
            kv => kv.Key,
            kv => secrets.IsSecretName(kv.Key) ? SecretRedactor.Mask : secrets.Value(kv.Value));

        _pendingPersistence++;
        Task.Run(
            async () =>
            {
                try
                {
                    if (!await StillOwnedAsync().ConfigureAwait(false))
                    {
                        return new PersistenceVariableUpdatesSaved(nodeId, false, NoLongerOwned);
                    }

                    foreach (var (name, value) in updatesCopy)
                    {
                        if (_variableWriteMode is VariableWriteMode.Execution or VariableWriteMode.Dual)
                        {
                            await _variableStore.SetVariableAsync(VariableScope.ForExecution(_executionId), name, executionCopy[name])
                                .ConfigureAwait(false);
                        }

                        if (_variableWriteMode is VariableWriteMode.Workflow or VariableWriteMode.Dual)
                        {
                            await _variableStore.SetVariableAsync(VariableScope.ForWorkflow(_definition.Id), name, value)
                                .ConfigureAwait(false);
                        }
                    }

                    return new PersistenceVariableUpdatesSaved(nodeId, true);
                }
                catch (Exception ex)
                {
                    return new PersistenceVariableUpdatesSaved(nodeId, false, ex.Message);
                }
            }).PipeTo(Self);
    }

    private void QueueUpdateExecutionStatus(ExecutionState state, DateTimeOffset? endTime = null, string? error = null)
    {
        if (_executionHistoryRepository == null || !_executionRecordReady)
        {
            return;
        }

        var redactedError = Secrets.Text(error);

        _pendingPersistence++;
        Task.Run(
            async () =>
            {
                try
                {
                    if (!await StillOwnedAsync().ConfigureAwait(false))
                    {
                        return new PersistenceExecutionStatusUpdated(state, false, NoLongerOwned);
                    }

                    await _executionHistoryRepository.UpdateExecutionStatusAsync(
                        _executionId,
                        state,
                        endTime,
                        redactedError).ConfigureAwait(false);

                    return new PersistenceExecutionStatusUpdated(state, true);
                }
                catch (Exception ex)
                {
                    return new PersistenceExecutionStatusUpdated(state, false, ex.Message);
                }
            }).PipeTo(Self);
    }

    private void HandlePersistenceNodeRecorded(PersistenceNodeRecorded message)
    {
        OnPersistenceAck();
        if (!message.Success)
        {
            _log.Warning(
                "⚠️ Failed to persist node execution record for node {NodeId} in execution {ExecutionId}: {Error}",
                message.NodeId,
                _executionId,
                message.Error ?? "unknown error");
        }
    }

    private void HandlePersistenceExecutionStatusUpdated(PersistenceExecutionStatusUpdated message)
    {
        OnPersistenceAck();
        if (!message.Success)
        {
            _log.Warning(
                "⚠️ Failed to persist execution status {State} for {ExecutionId}: {Error}",
                message.State,
                _executionId,
                message.Error ?? "unknown error");
        }
    }

    private void HandlePersistenceSnapshotSaved(PersistenceSnapshotSaved message)
    {
        OnPersistenceAck();
        if (message.Success)
        {
            _log.Debug("💾 Snapshot persisted for execution {ExecutionId}", _executionId);
        }
        else
        {
            _log.Warning(
                "⚠️ Snapshot persistence failed for execution {ExecutionId}: {Error}",
                _executionId,
                message.Error ?? "unknown error");
        }
    }

    private void HandlePersistenceVariableUpdatesSaved(PersistenceVariableUpdatesSaved message)
    {
        OnPersistenceAck();
        if (!message.Success)
        {
            _log.Warning(
                "⚠️ Failed to persist variable updates for node {NodeId} in execution {ExecutionId}: {Error}",
                message.NodeId,
                _executionId,
                message.Error ?? "unknown error");
        }
    }

    private sealed record PersistenceExecutionCreated(bool Success, string? Error = null);

    private sealed class TerminalGraceElapsed
    {
        public static readonly TerminalGraceElapsed Instance = new();
    }

    private sealed class TerminalStopTimedOut
    {
        public static readonly TerminalStopTimedOut Instance = new();
    }

    private sealed record PersistenceNodeRecorded(string NodeId, bool Success, string? Error = null);

    private sealed record PersistenceExecutionStatusUpdated(ExecutionState State, bool Success, string? Error = null);

    private sealed record PersistenceSnapshotSaved(bool Success, string? Error = null);

    private sealed record PersistenceVariableUpdatesSaved(string NodeId, bool Success, string? Error = null);

    /// <summary>🌍 V3 — the stored variable layers, read off-thread and piped back to self.</summary>
    private sealed record VariablesHydrated(
        IReadOnlyDictionary<string, object?>? Global,
        IReadOnlyDictionary<string, object?>? WorkflowScoped,
        bool Success,
        string? Error = null)
    {
        /// <summary>🔒 Plan 08 — stored variables marked secret.</summary>
        public IReadOnlyCollection<string> StoredSecretNames { get; init; } = Array.Empty<string>();
    }

    #endregion
}
