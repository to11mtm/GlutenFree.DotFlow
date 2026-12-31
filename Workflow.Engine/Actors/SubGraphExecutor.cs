// <copyright file="SubGraphExecutor.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Actors;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Akka.Actor;
using Akka.Event;
using LanguageExt;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Core.Models;
using Workflow.Engine.Messages;
using Workflow.Engine.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>
/// Executes a scoped subset of a workflow's nodes as a contained unit~ ✨
/// </summary>
/// <remarks>
/// <para>
/// CopilotNote: Phase 2.2.0a — SubGraphExecutor is the primitive that loop modules (2.2.2)
/// and parallel modules (2.2.3) use to run iteration/branch bodies. It is intentionally
/// lean — no pause/resume/snapshot, no variable-store persistence.
/// </para>
/// <para>
/// §12.4 / §10.3 sub-graph parity: per-node error handling (retry / continue / fail) goes through
/// the shared <see cref="NodeFailureCore"/>, exactly like <see cref="WorkflowExecutor"/>. Body nodes
/// see the body's variables (passed in by the owning construct) and their <c>VariableUpdates</c> are
/// applied and reported up on <see cref="SubGraphCompleted"/> / <see cref="SubGraphFailed"/>, where the
/// construct (and finally the WorkflowExecutor) applies and persists them~ 💾.
/// </para>
/// <para>
/// Lifecycle: construct → PreStart auto-runs entry nodes → node actors report back →
/// when all scope nodes complete/fail/skip → send SubGraphCompleted/SubGraphFailed to Context.Parent.
/// </para>
/// <para>
/// Port-aware routing is applied here identically to <see cref="WorkflowExecutor"/>:
/// if a NodeExecutionCompleted carries ActivePorts, only those branches fire~ .
/// </para>
/// <para>
/// The refactor to extract a shared <c>WorkflowDispatchCore</c> used by both this and
/// WorkflowExecutor is deferred to Phase 2.2.0b when loop scope adds enough complexity
/// to make the abstraction pay off. For now, core logic is duplicated and clearly marked. UwU .
/// </para>
/// </remarks>
public class SubGraphExecutor : ReceiveActor
{
    private readonly Guid _parentExecutionId;
    private readonly WorkflowDefinition _definition;
    private readonly System.Collections.Generic.HashSet<string> _scopeNodeIds;   // null = no restriction (all reachable)
    private readonly IReadOnlyList<string> _entryNodeIds;
    private readonly Dictionary<string, object?> _inputs;
    private readonly IServiceProvider _serviceProvider;
    private readonly string? _subGraphId;
    private readonly ILoggingAdapter _log;
    private readonly IExecutionHistoryRepository? _historyRepository;

    /// <summary>§12.10 follow-up: the constructs this body runs inside, outermost first (empty = none known).</summary>
    private readonly IReadOnlyList<ScopeStep> _scopePath;

    // §10.1 — outer nodes' outputs for body binding (see NodeAncestry)~
    private readonly IReadOnlyDictionary<string, Dictionary<string, object?>>? _outerOutputs;

    /// <summary>
    /// CopilotNote: Phase 2.2.0b hierarchical cancellation — linked to the parent executor's token.
    /// When the parent workflow completes/fails, the linked CTS fires and in-flight node modules
    /// observe their token and throw OperationCanceledException cooperatively~ 🔗🛑
    /// </summary>
    private readonly CancellationTokenSource _linkedCts;

    // ── Execution tracking (inlined: no WorkflowExecutionContext — lean on purpose) ─────────────
    private readonly Dictionary<string, IActorRef> _nodeActors = new();
    private readonly Dictionary<string, Dictionary<string, object?>> _nodeOutputs = new();
    private readonly Dictionary<string, Dictionary<string, object?>> _nodeInputs = new();
    private readonly System.Collections.Generic.HashSet<string> _completedNodes = new();
    private readonly System.Collections.Generic.HashSet<string> _failedNodes = new();
    private readonly System.Collections.Generic.HashSet<string> _runningNodes = new();
    private readonly System.Collections.Generic.HashSet<string> _skippedNodes = new();

    /// <summary>
    /// CopilotNote: Phase 2.2.2 — set to <see langword="true"/> when any node inside this
    /// sub-graph emits the sentinel output key <c>__loop_break__</c> (from BreakModule).
    /// Propagated to the parent via <see cref="SubGraphCompleted.BreakRequested"/>~ ⏹️.
    /// </summary>
    private bool _breakRequested;

    /// <summary>
    /// CopilotNote: Phase 2.2.2 — set to <see langword="true"/> when any node inside this
    /// sub-graph emits the sentinel output key <c>__loop_continue__</c> (from ContinueModule).
    /// Propagated to the parent via <see cref="SubGraphCompleted.ContinueRequested"/>~ ⏭️.
    /// </summary>
    private bool _continueRequested;

    // ── Graph (built from scoped connections in PreStart) ────────────────────────────────────────
    private readonly Dictionary<string, List<string>> _nodeSuccessors = new();
    private readonly Dictionary<string, List<string>> _nodePredecessors = new();

    /// <summary>
    /// Shared port-aware routing core — initialised at the end of <see cref="BuildGraph"/>.
    /// Delegates <c>ExecuteReadySuccessors</c>, <c>TryFireSuccessor</c>, and
    /// <c>TrySkipNodeDownstream</c> to eliminate the copy-paste with <see cref="WorkflowExecutor"/>~ 🎯.
    /// CopilotNote: Phase 2.2.3-followup — dispatch-core extraction; no behaviour change.
    /// </summary>
    private DispatchCore? _dispatchCore;

    /// <summary>§12.4: shared boundary → retry / continue / fail decision (no boundary stack here).</summary>
    private readonly NodeFailureCore _failureCore;

    /// <summary>§12.4: retries already scheduled per node in this sub-graph run.</summary>
    private readonly Dictionary<string, int> _retryAttempts = new();

    /// <summary>§12.4: scheduled, not yet fired retries — the sub-graph is not complete while any are pending.</summary>
    private readonly Dictionary<string, ICancelable> _pendingRetries = new();

    /// <summary>§10.3: variables as this body sees them, plus the writes made inside it.</summary>
    // 🔀 Stage 7.2 — connections whose condition was false (or lost on priority)~
    private readonly System.Collections.Generic.HashSet<ConnectionDefinition> _inactiveEdges = new();

    // 🚑 §12.7 — handler paths of failing body nodes~
    private readonly ErrorHandlerCore _errorHandlers;

    /// <summary>§12.7: an active-port name no connection uses — routes "skip every successor".</summary>
    private const string NoPortFires = "\u0000none";

    private readonly BodyVariables _variables;

    /// <summary>
    /// §12.10: constructs nested in this body (loop in a loop, try/catch in a loop, …) run as their
    /// own construct actors, children of this sub-graph — shared with <see cref="WorkflowExecutor"/>~ 🧩.
    /// </summary>
    private readonly ConstructSpawnCore _constructs;

    /// <summary>Set once <see cref="SubGraphCompleted"/> / <see cref="SubGraphFailed"/> was sent; later reports are ignored.</summary>
    private bool _finished;

    /// <summary>
    /// 🌊 Stage 7.7 (§9.5) — the streaming regions lying wholly inside this body (computed on first
    /// use). A region that would cross the body's boundary isn't one here: the designer refuses
    /// such a stream, and its nodes run as ordinary nodes~.
    /// </summary>
    private IReadOnlyList<Workflow.Engine.Streaming.StreamRegion>? _streamRegions;

    /// <summary>🌊 Stage 7.7 — running region actors, with the region's source and start time.</summary>
    private readonly Dictionary<IActorRef, (string SourceNodeId, DateTimeOffset StartedAt)> _regionActors = new();

    // 🧯 Stage 7.8 — a failed region stage → its region's last stage, until continue / handler / retry settles it~
    private readonly Dictionary<string, string> _regionStops = new(StringComparer.Ordinal);

    private NodeDefinition? FindNode(string nodeId)
        => _definition.Nodes.Find(n => n.Id == nodeId).Match(Some: n => (NodeDefinition?)n, None: () => null);

    // ── Private persistence confirmation ────────────────────────────────────────────────────────
    private sealed record NodePersisted(string NodeId, bool Success);

    /// <summary>
    /// Initializes a new SubGraphExecutor.
    /// The actor auto-starts execution from <paramref name="entryNodeIds"/> in PreStart~ .
    /// </summary>
    /// <param name="parentExecutionId">Parent execution ID used for history record correlation. .</param>
    /// <param name="definition">The full workflow definition containing nodes/connections. .</param>
    /// <param name="scopeNodeIds">
    /// The node IDs in scope for this sub-graph. Only these nodes will be executed.
    /// Pass an empty collection to run all nodes reachable from <paramref name="entryNodeIds"/>.
    /// </param>
    /// <param name="entryNodeIds">Entry-point node IDs (first to be executed in this sub-graph). .</param>
    /// <param name="inputs">Inputs available to all nodes in this sub-graph. .</param>
    /// <param name="serviceProvider">DI service provider for module resolution and persistence. .</param>
    /// <param name="subGraphId">Optional identifier persisted on node records for query correlation. ️.</param>
    /// <param name="parentToken">
    /// Optional parent cancellation token (Phase 2.2.0b).
    /// When non-default, the sub-graph's linked CTS is chained to this token so the parent
    /// workflow executor can cancel all in-flight sub-graph nodes cooperatively~ 🔗🛑
    /// </param>
    /// <param name="variables">
    /// §10.3: the workflow variables as this body should see them (null = none). Passed to every
    /// body node, and updated by their writes.
    /// </param>
    /// <param name="scopePath">
    /// §12.10 follow-up: the constructs this body runs inside, outermost first, ending with the step
    /// of the construct that spawned it (null = empty). Stamped on every history record and passed on
    /// to constructs nested in this body.
    /// </param>
    public SubGraphExecutor(
        Guid parentExecutionId,
        WorkflowDefinition definition,
        IReadOnlyCollection<string> scopeNodeIds,
        IReadOnlyCollection<string> entryNodeIds,
        Dictionary<string, object?> inputs,
        IServiceProvider serviceProvider,
        string? subGraphId = null,
        CancellationToken parentToken = default,
        IReadOnlyDictionary<string, object?>? variables = null,
        IReadOnlyList<ScopeStep>? scopePath = null,
        IReadOnlyDictionary<string, Dictionary<string, object?>>? outerOutputs = null)
    {
        _parentExecutionId = parentExecutionId;
        _definition = definition;
        _scopeNodeIds = scopeNodeIds.Count > 0 ? scopeNodeIds.ToHashSet() : new System.Collections.Generic.HashSet<string>();
        _entryNodeIds = entryNodeIds.ToList();
        _inputs = inputs;
        _serviceProvider = serviceProvider;
        _subGraphId = subGraphId;
        _log = Context.GetLogger();
        _historyRepository = serviceProvider.GetService(typeof(IExecutionHistoryRepository)) as IExecutionHistoryRepository;
        _variables = new BodyVariables(variables);
        _scopePath = scopePath ?? ScopeStep.EmptyPath;
        _outerOutputs = outerOutputs;

        _failureCore = new NodeFailureCore(
            // 🧯 Stage 7.8 — a region stage may opt into its source's error handling~
            getNode: nodeId => Workflow.Engine.Streaming.RegionErrorHandling.Effective(
                FindNode(nodeId),
                id => FindStreamRegion(id)?.SourceNodeIds.FirstOrDefault(),
                FindNode),
            workflowErrorHandling: _definition.ErrorHandling,
            tryHandleWithBoundary: (_, _) => false,
            retryAttempts: nodeId => _retryAttempts.GetValueOrDefault(nodeId, 0),
            scheduleRetry: ScheduleNodeRetry,
            continueAfterFailure: ContinueAfterNodeFailure,
            fail: ReportFailure,
            log: _log,
            runErrorHandler: RunErrorHandler,
            executionId: _parentExecutionId);

        // 🚑 §12.7 — a failing body node's handler path runs as a nested sub-graph~
        _errorHandlers = new ErrorHandlerCore(
            definition: _definition,
            executionId: _parentExecutionId,
            serviceProvider: _serviceProvider,
            spawnChild: (props, name) =>
            {
                var child = Context.ActorOf(props, name);
                Context.Watch(child);
                return child;
            },
            cancellationToken: () => _linkedCts.Token,
            currentVariables: () => new Dictionary<string, object?>(_variables.Current),
            scopePath: () => _scopePath,
            outerOutputs: () => NodeAncestry.Snapshot(_outerOutputs, _nodeOutputs),
            log: _log);

        _constructs = new ConstructSpawnCore(
            definition: _definition,
            executionId: _parentExecutionId,
            serviceProvider: _serviceProvider,
            isSettled: nodeId => _completedNodes.Contains(nodeId) || _failedNodes.Contains(nodeId) || _skippedNodes.Contains(nodeId),
            isSkipped: nodeId => _skippedNodes.Contains(nodeId),
            markSkipped: nodeId =>
            {
                // The nested construct's scope is computed over the whole definition — only nodes in
                // this body count towards IsComplete~
                if (_nodeSuccessors.ContainsKey(nodeId))
                {
                    _skippedNodes.Add(nodeId);
                }
            },
            executeReadySuccessors: ExecuteReadySuccessors,
            setNodeOutputs: (nodeId, outputs) => _nodeOutputs[nodeId] = outputs,
            spawnChild: (props, name) =>
            {
                var child = Context.ActorOf(props, name);
                Context.Watch(child);
                return child;
            },
            cancellationToken: () => _linkedCts.Token,

            // A copy: the construct actor's constructor runs on another thread while this body goes on~
            currentVariables: () => new Dictionary<string, object?>(_variables.Current),
            initialContext: () =>
            {
                var initialContext = new Dictionary<string, object?>(_inputs);
                foreach (var (k, v) in _variables.Current)
                {
                    initialContext[k] = v;
                }

                return initialContext;
            },
            scopePath: () => _scopePath,
            outerOutputs: () => NodeAncestry.Snapshot(_outerOutputs, _nodeOutputs),
            log: _log);

        // Phase 2.2.0b: create a linked CTS so parent cancellation propagates here~ 🔗🛑
        _linkedCts = parentToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(parentToken)
            : new CancellationTokenSource();

        // Message handlers
        Receive<NodeExecutionCompleted>(HandleNodeCompleted);
        Receive<EdgesDecided>(HandleEdgesDecided);
        Receive<NodeExecutionFailed>(HandleNodeFailed);

        // The validator refuses such workflows. This is for one that it can't see through.
        Receive<NodeWaitRequested>(m => HandleNodeFailed(new NodeExecutionFailed(
            m.NodeId,
            new InvalidOperationException($"Node '{m.NodeId}' waits inside a loop, branch, try/catch, transaction or error handler path. A wait works only at the top level of a workflow."),
            _parentExecutionId,
            TimeSpan.Zero)));
        Receive<RetryNode>(HandleRetryNode);
        Receive<Terminated>(HandleTerminated);
        Receive<SubGraphCompleted>(HandleErrorHandlerCompleted);
        Receive<SubGraphFailed>(HandleErrorHandlerFailed);
        Receive<NodePersisted>(_ => { }); // fire-and-forget persistence acknowledgement

        // 🌊 Stage 7.7 (§9.5): streaming regions inside the body run as one pipeline, like at the top level~
        Receive<StreamRegionCompleted>(HandleStreamRegionCompleted);
        Receive<StreamRegionFailed>(HandleStreamRegionFailed);

        // §12.10: nested constructs — same request → spawn → completion flow as WorkflowExecutor~ 🧩
        Receive<NodeLoopExecutionRequested>(_constructs.Request);
        Receive<NodeParallelExecutionRequested>(_constructs.Request);
        Receive<NodeTryCatchExecutionRequested>(_constructs.Request);
        Receive<NodeTransactionExecutionRequested>(_constructs.Request);
        Receive<LoopCompleted>(m => OnConstructCompleted(m.VariableUpdates, () => _constructs.OnLoopCompleted(m, TryReportSuccess)));
        Receive<ParallelCompleted>(m => OnConstructCompleted(m.VariableUpdates, () => _constructs.OnParallelCompleted(m, TryReportSuccess), m.BreakRequested, m.ContinueRequested));
        Receive<TryCatchCompleted>(m => OnConstructCompleted(m.VariableUpdates, () => _constructs.OnTryCatchCompleted(m, TryReportSuccess), m.BreakRequested, m.ContinueRequested));
        Receive<TransactionCompleted>(m => OnConstructCompleted(m.VariableUpdates, () => _constructs.OnTransactionCompleted(m, TryReportSuccess), m.BreakRequested, m.ContinueRequested));
        Receive<LoopFailed>(m => OnConstructFailed(m.LoopNodeId, m.Error, m.VariableUpdates));
        Receive<ParallelFailed>(m => OnConstructFailed(m.ParallelNodeId, m.Error, m.VariableUpdates));
        Receive<TryCatchFailed>(m => OnConstructFailed(m.TryCatchNodeId, m.Error, m.VariableUpdates));
        Receive<TransactionFailed>(m => OnConstructFailed(m.TransactionNodeId, m.Error, m.VariableUpdates));

        // A nested loop announces its scope to its parent; a body's history records get their loop
        // metadata from the scope path instead (see QueuePersistNode), so it just accepts these~ 🔁
        Receive<PushLoopScope>(_ => { });
        Receive<PopLoopScope>(_ => { });

        // Phase 2.2.0b: cooperative cancel — cancels the linked CTS so in-flight nodes observe it~ 🛑
        Receive<CooperativeCancelSubGraph>(msg =>
        {
            _log.Info(
                "🛑 SubGraph {SubGraphId}: cooperative cancel requested (reason: {Reason})",
                _subGraphId, msg.Reason ?? "none");
            _linkedCts.Cancel();
        });
    }

    /// <summary>
    /// Creates Props for spawning a SubGraphExecutor actor~ .
    /// </summary>
    public static Props Props(
        Guid parentExecutionId,
        WorkflowDefinition definition,
        IReadOnlyCollection<string> scopeNodeIds,
        IReadOnlyCollection<string> entryNodeIds,
        Dictionary<string, object?> inputs,
        IServiceProvider serviceProvider,
        string? subGraphId = null,
        CancellationToken parentToken = default,
        IReadOnlyDictionary<string, object?>? variables = null,
        IReadOnlyList<ScopeStep>? scopePath = null,
        IReadOnlyDictionary<string, Dictionary<string, object?>>? outerOutputs = null)
    {
        return Akka.Actor.Props.Create(() => new SubGraphExecutor(
            parentExecutionId, definition, scopeNodeIds, entryNodeIds,
            inputs, serviceProvider, subGraphId, parentToken, variables, scopePath, outerOutputs));
    }

    #region Lifecycle

    /// <inheritdoc/>
    protected override void PreStart()
    {
        base.PreStart();
        BuildGraph();

        if (_nodeSuccessors.Count == 0)
        {
            // Empty sub-graph — complete immediately
            _log.Warning("⚠️ SubGraph {SubGraphId} has no scope nodes — completing immediately", _subGraphId);
            Context.Parent.Tell(new SubGraphCompleted(_subGraphId, new Dictionary<string, object?>()));
            Context.Stop(Self);
            return;
        }

        // Start entry nodes (or all zero-inDegree nodes within scope if not specified)
        var startNodes = _entryNodeIds.Count > 0
            ? _entryNodeIds.Where(id => _nodeSuccessors.ContainsKey(id))
            : _nodePredecessors.Where(kv => kv.Value.Count == 0).Select(kv => kv.Key);

        foreach (var nodeId in startNodes)
        {
            ExecuteNode(nodeId);
        }

        _log.Info(
            " SubGraph {SubGraphId} started under execution {ExecutionId} ({ScopeCount} node(s) in scope)",
            _subGraphId,
            _parentExecutionId,
            _nodeSuccessors.Count);
    }

    /// <inheritdoc/>
    protected override void PostStop()
    {
        foreach (var pending in _pendingRetries.Values)
        {
            pending.Cancel();
        }

        // Phase 2.2.0b: dispose linked CTS to unregister from parent token — prevents leaks~ 🧹💖
        _linkedCts.Dispose();
        base.PostStop();
    }

    #endregion

    #region Graph Building

    /// <summary>
    /// Builds the sub-graph's adjacency lists from definition connections,
    /// restricted to nodes in <see cref="_scopeNodeIds"/>~ .
    /// </summary>
    private void BuildGraph()
    {
        // Determine which nodes are in scope
        var scopedNodes = _scopeNodeIds.Count > 0
            ? _definition.Nodes.Where(n => _scopeNodeIds.Contains(n.Id))
            : _definition.Nodes;

        foreach (var node in scopedNodes)
        {
            _nodeSuccessors[node.Id] = new List<string>();
            _nodePredecessors[node.Id] = new List<string>();
        }

        foreach (var conn in _definition.Connections)
        {
            // Only include connections where both ends are in scope
            if (!_nodeSuccessors.ContainsKey(conn.SourceNodeId) ||
                !_nodePredecessors.ContainsKey(conn.TargetNodeId))
            {
                continue;
            }

            if (!_nodeSuccessors[conn.SourceNodeId].Contains(conn.TargetNodeId))
            {
                _nodeSuccessors[conn.SourceNodeId].Add(conn.TargetNodeId);
            }

            if (!_nodePredecessors[conn.TargetNodeId].Contains(conn.SourceNodeId))
            {
                _nodePredecessors[conn.TargetNodeId].Add(conn.SourceNodeId);
            }
        }

        _log.Debug(
            " SubGraph {SubGraphId} graph built: {NodeCount} nodes, starting from: [{EntryNodes}]",
            _subGraphId,
            _nodeSuccessors.Count,
            string.Join(", ", _entryNodeIds));

        // Phase 2.2.3-followup: wire up the shared dispatch core now that the scoped graph is ready~ 🎯
        _dispatchCore = new DispatchCore(
            definition: _definition,
            nodeSuccessors: _nodeSuccessors,
            nodePredecessors: _nodePredecessors,
            isRunning: nodeId => _runningNodes.Contains(nodeId),
            isCompleted: nodeId => _completedNodes.Contains(nodeId),
            isFailed: nodeId => _failedNodes.Contains(nodeId),
            isSkipped: nodeId => _skippedNodes.Contains(nodeId),
            executeNode: ExecuteNode,
            markNodeSkipped: nodeId =>
            {
                _skippedNodes.Add(nodeId);
                _log.Debug("⏭️ SubGraph {SubGraphId}: skipping node {NodeId}", _subGraphId, nodeId);
            },
            checkCompletionAfterSkipPropagation: () =>
            {
                if (IsComplete())
                {
                    ReportSuccess();
                }
            },
            log: _log);
    }

    #endregion

    #region Node Execution ⚡

    /// <summary>
    /// Executes a scoped node by spawning a <see cref="NodeExecutor"/> child actor~ ⚡.
    /// </summary>
    private void ExecuteNode(string nodeId)
    {
        var nodeDef = _definition.Nodes.Find(n => n.Id == nodeId).Match(
            Some: n => (NodeDefinition?)n,
            None: () => null);

        if (nodeDef == null)
        {
            _log.Error("❌ SubGraph {SubGraphId}: node definition not found for '{NodeId}'", _subGraphId, nodeId);
            ReportFailure(nodeId, new InvalidOperationException($"Node '{nodeId}' not found in sub-graph scope"));
            return;
        }

        _log.Debug("⚡ SubGraph {SubGraphId}: executing node {NodeId}", _subGraphId, nodeId);

        // 🌊 Stage 7.7 (§9.5) — as in WorkflowExecutor: reaching a region's source runs the whole
        // region as one pipeline; any other member runs as part of it~
        if (FindStreamRegion(nodeId) is { } region)
        {
            if (string.Equals(region.SourceNodeIds.FirstOrDefault(), nodeId, StringComparison.Ordinal))
            {
                ExecuteStreamRegion(region, nodeId);
            }

            return;
        }

        var nodeInputs = GatherNodeInputs(nodeId);
        _nodeInputs[nodeId] = new Dictionary<string, object?>(nodeInputs);
        _runningNodes.Add(nodeId);
        PublishNodeEvent(new NodeStateChanged(nodeId, _parentExecutionId, NodeExecutionState.Pending, NodeExecutionState.Running, DateTimeOffset.UtcNow));

        var actorName = $"sgnode-{nodeId.Replace(".", "-")}";
        var nodeActor = Context.ActorOf(
            NodeExecutor.Props(
                nodeId,
                nodeDef,
                nodeInputs,
                _parentExecutionId,
                _serviceProvider,
                _linkedCts.Token,
                ScopeStep.TransactionConnectionIds(_scopePath),
                Workflow.Modules.Builtin.Flow.SignalAddressModule.WaitTypesFor(nodeDef, _definition)),
            actorName);

        Context.Watch(nodeActor);
        _nodeActors[nodeId] = nodeActor;

        nodeActor.Tell(new Execute(
            nodeId,
            nodeInputs.ToHashMap(),
            _parentExecutionId,
            _variables.CurrentAsHashMap(),
            NodeAncestry.ViewFor(_definition, nodeId, _outerOutputs, _nodeOutputs)));
    }

    /// <summary>🌊 Stage 7.7 — the streaming regions wholly inside this body.</summary>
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
            var schemas = new Dictionary<string, ModuleSchema?>(StringComparer.Ordinal);
            ModuleSchema? SchemaOf(string nodeId)
            {
                if (!schemas.TryGetValue(nodeId, out var schema))
                {
                    var node = _definition.Nodes.Find(n => n.Id == nodeId).IfNoneUnsafe((NodeDefinition?)null);

                    // §9.4: the version the node will actually run (pins included)~
                    schema = node is null ? null : Workflow.Modules.ModuleResolution.Resolve(registry, node).Module?.Schema;
                    schemas[nodeId] = schema;
                }

                return schema;
            }

            // Detected over the whole definition so region indices match the top level's~
            _streamRegions = Workflow.Engine.Streaming.StreamRegionDetector.Regions(_definition, SchemaOf)
                .Where(r => r.NodeIds.All(_nodeSuccessors.ContainsKey))
                .ToList();
            return _streamRegions;
        }
    }

    private Workflow.Engine.Streaming.StreamRegion? FindStreamRegion(string nodeId)
        => StreamRegions.FirstOrDefault(r => r.NodeIds.Contains(nodeId, StringComparer.Ordinal));

    /// <summary>🌊 Stage 7.7 — spawns a <see cref="StreamRegionExecutor"/> for a region whose source was reached.</summary>
    private void ExecuteStreamRegion(Workflow.Engine.Streaming.StreamRegion region, string sourceNodeId)
    {
        // Every member is running for the region's lifetime (a retry re-runs the whole region, so
        // members skipped by the failed run are running again)~
        foreach (var memberId in region.NodeIds)
        {
            _skippedNodes.Remove(memberId);
            _failedNodes.Remove(memberId);
            _completedNodes.Remove(memberId);
            _runningNodes.Add(memberId);
            PublishNodeEvent(new NodeStateChanged(memberId, _parentExecutionId, NodeExecutionState.Pending, NodeExecutionState.Running, DateTimeOffset.UtcNow));
        }

        var inputs = GatherNodeInputs(sourceNodeId);
        _nodeInputs[sourceNodeId] = new Dictionary<string, object?>(inputs);

        var actor = Context.ActorOf(
            StreamRegionExecutor.Props(
                region,
                _definition,
                inputs,
                _variables.CurrentAsHashMap(),
                _parentExecutionId,
                _serviceProvider,
                _linkedCts.Token,
                ScopeStep.TransactionConnectionIds(_scopePath)),
            $"sg-stream-region-{region.Index}-{Guid.NewGuid():N}");

        Context.Watch(actor);
        _regionActors[actor] = (sourceNodeId, DateTimeOffset.UtcNow);
        actor.Tell(new ExecuteStreamRegion());
    }

    /// <summary>
    /// Gathers inputs for a node from workflow inputs and predecessor outputs,
    /// following connection port mappings~ .
    /// Mirrors <see cref="WorkflowExecutor"/> FanIn branch snapshots so scoped FanIn nodes
    /// do not silently aggregate zero branches (J2)~ 🪄.
    /// </summary>
    private Dictionary<string, object?> GatherNodeInputs(string nodeId)
    {
        var inputs = new Dictionary<string, object?>(_inputs);

        var incomingConnections = _definition.Connections
            .Where(c => c.TargetNodeId == nodeId && _nodeSuccessors.ContainsKey(c.SourceNodeId))
            .ToList();

        // Phase 2.2.3b/J2: collect ordered per-branch payloads for barrier nodes (FanInModule)~ 🪄
        // Each entry is the full source-node output dictionary, in declaration-order of scoped connections.
        var incomingBranches = new List<Dictionary<string, object?>>(incomingConnections.Count);

        // UX-F2/J2: parallel per-branch metadata, index-aligned with __incomingBranches__~ 🏷️
        var incomingBranchMeta = new List<Dictionary<string, object?>>(incomingConnections.Count);

        foreach (var conn in incomingConnections)
        {
            // ⏭️ Plan 09 — a run-after edge only sequences: no data, no FanIn branch~
            if (conn.IsRunAfter)
            {
                continue;
            }

            // 🔀 Stage 7.2 — a false edge carries nothing (an empty payload keeps FanIn positions)~
            if (_inactiveEdges.Contains(conn) || !_nodeOutputs.TryGetValue(conn.SourceNodeId, out var sourceOutputs))
            {
                // Predecessor was skipped — record an empty payload to preserve branch positions.
                incomingBranches.Add(new Dictionary<string, object?>());
                incomingBranchMeta.Add(new Dictionary<string, object?>
                {
                    ["sourceNodeId"] = conn.SourceNodeId,
                    ["sourcePortName"] = conn.SourcePortName,
                });
                continue;
            }

            if (sourceOutputs.TryGetValue(conn.SourcePortName, out var outputValue))
            {
                inputs[conn.TargetPortName] = outputValue;
            }

            // Also copy all outputs with prefix for flexibility
            foreach (var (key, value) in sourceOutputs)
            {
                inputs[$"{conn.SourceNodeId}.{key}"] = value;
            }

            incomingBranches.Add(new Dictionary<string, object?>(sourceOutputs));
            incomingBranchMeta.Add(new Dictionary<string, object?>
            {
                ["sourceNodeId"] = conn.SourceNodeId,
                ["sourcePortName"] = conn.SourcePortName,
            });
        }

        inputs["__incomingBranches__"] = incomingBranches;
        inputs["__incomingBranchMeta__"] = incomingBranchMeta;

        return inputs;
    }

    #endregion

    #region Node Completion / Failure

    /// <summary>
    /// Handles a successful node completion, applies port-aware routing, checks for sub-graph completion~ ✅.
    /// </summary>
    private void HandleNodeCompleted(NodeExecutionCompleted message)
    {
        // 🔀 Stage 7.2 — conditional edges, decided before anything changes (a bad condition is a
        // failure of this node). They're evaluated off this thread and HandleEdgesDecided carries
        // on; the node stays running meanwhile~
        if (EdgeRouting.IsConditional(_definition, message.NodeId))
        {
            var variables = new Dictionary<string, object?>(_variables.Current);
            foreach (var (name, value) in message.VariableUpdates ?? HashMap<string, object?>.Empty)
            {
                variables[name] = value;
            }

            var outputs = message.Outputs
                .Select(kv => new KeyValuePair<string, object?>(kv.Key, kv.Value))
                .ToDictionary(kv => kv.Key, kv => kv.Value);
            var condition = EdgeRouting.ConditionContext(_definition, message.NodeId, outputs, _serviceProvider, variables, _outerOutputs, _nodeOutputs);
            EdgeRouting.DecideInBackground(message, _definition, outputs, condition, Self, _linkedCts.Token);
            return;
        }

        CompleteNode(message, firedEdges: null);
    }

    /// <summary>🔀 A conditional node's edges are decided: fail the node, or complete it and route.</summary>
    private void HandleEdgesDecided(EdgesDecided message)
    {
        if (_finished)
        {
            return; // the body ended (failed, cancelled) while the conditions ran~
        }

        var completed = message.Completed;
        if (message.Error is not null)
        {
            _log.Error("🔀 {Error}", message.Error.Message);
            HandleNodeFailed(new NodeExecutionFailed(completed.NodeId, message.Error, _parentExecutionId, completed.Duration));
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

        ErrorHandlerCounters.Reset(_parentExecutionId, nodeId); // §12.7: a success ends a failure streak
        _runningNodes.Remove(nodeId);
        _completedNodes.Add(nodeId);

        _nodeOutputs[nodeId] = message.Outputs
            .Select(kv => new KeyValuePair<string, object?>(kv.Key, kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        // §10.3: later body nodes see this write; it is reported up when the sub-graph ends~ 💾
        if (message.VariableUpdates is { Count: > 0 } varUpdates)
        {
            ApplyBodyWrites(varUpdates.Select(kv => new KeyValuePair<string, object?>(kv.Key, kv.Value)));
        }

        // Phase 2.2.2: detect loop break/continue sentinel keys from BreakModule/ContinueModule~ ⏹️⏭️
        if (message.Outputs.ContainsKey("__loop_break__"))
        {
            _breakRequested = true;
        }

        if (message.Outputs.ContainsKey("__loop_continue__"))
        {
            _continueRequested = true;
        }

        // Clean up actor ref
        if (_nodeActors.TryGetValue(nodeId, out var actor))
        {
            Context.Unwatch(actor);
            Context.Stop(actor);
            _nodeActors.Remove(nodeId);
        }

        // Persist under the parent execution ID for history correlation (test 6) — before the
        // captured inputs are dropped, so the record keeps them like a top-level one~
        QueuePersistNode(nodeId, message.Duration, NodeExecutionState.Completed);
        _nodeInputs.Remove(nodeId);
        PublishNodeEvent(message with { Outputs = HashMap<string, object?>.Empty, VariableUpdates = null });

        // §12.10: a construct nested in this body spawns its own actor instead of routing its
        // successors as a plain node; it fires its done port when it completes~ 🧩
        if (_constructs.TryStart(nodeId))
        {
            TryReportSuccess();
            return;
        }

        if (IsComplete())
        {
            ReportSuccess();
            return;
        }

        if (firedEdges is not null)
        {
            foreach (var connection in _definition.Connections.Where(c => c.SourceNodeId == nodeId && !firedEdges.Contains(c)))
            {
                _inactiveEdges.Add(connection);
            }

            _dispatchCore!.ExecuteReadySuccessorsVia(nodeId, firedEdges);
        }
        else
        {
            ExecuteReadySuccessors(nodeId, message.ActivePorts);
        }
    }

    /// <summary>
    /// 🌊 Stage 7.7 — a body's region finished: every member is complete, the terminal stage's outputs
    /// are stored under its id, and the body carries on from it (as in WorkflowExecutor)~.
    /// </summary>
    private void HandleStreamRegionCompleted(StreamRegionCompleted message)
    {
        if (_finished || !_regionActors.Remove(Sender))
        {
            return;
        }

        Context.Unwatch(Sender);
        Context.Stop(Sender);

        foreach (var nodeId in message.NodeIds)
        {
            _runningNodes.Remove(nodeId);
            _completedNodes.Add(nodeId);

            if (message.ItemCounts.TryGetValue(nodeId, out var itemCount))
            {
                var outputs = new Dictionary<string, object?> { ["itemCount"] = itemCount };
                if (message.ItemErrors?.TryGetValue(nodeId, out var errors) == true)
                {
                    outputs["errors"] = errors;
                    outputs["errorCount"] = (long)errors.Count;
                }

                _nodeOutputs[nodeId] = outputs;
            }
        }

        _nodeOutputs[message.TerminalNodeId] = new Dictionary<string, object?>(message.Outputs);

        foreach (var nodeId in message.NodeIds)
        {
            QueuePersistNode(nodeId, message.Duration, NodeExecutionState.Completed);
            PublishNodeEvent(new NodeExecutionCompleted(nodeId, HashMap<string, object?>.Empty, _parentExecutionId, message.Duration));
        }

        _nodeInputs.Remove(message.NodeIds.FirstOrDefault() ?? string.Empty);

        // 📡 the final per-stage counts, as a top-level region publishes them~
        Context.System.EventStream.Publish(new StreamRegionProgress(
            _parentExecutionId,
            message.RegionIndex,
            message.ItemCounts,
            message.Duration,
            DateTimeOffset.UtcNow));

        if (IsComplete())
        {
            ReportSuccess();
            return;
        }

        ExecuteReadySuccessors(message.TerminalNodeId);
    }

    /// <summary>
    /// 🌊 Stage 7.7 — a body's region failed: the blamed node fails like any body node (so retry,
    /// continue, an error handler or the enclosing try/catch apply); the other members are skipped~.
    /// </summary>
    private void HandleStreamRegionFailed(StreamRegionFailed message)
    {
        if (_finished || !_regionActors.Remove(Sender, out var run))
        {
            return;
        }

        Context.Unwatch(Sender);
        Context.Stop(Sender);

        var failedNodeId = message.FailedNodeId;
        var order = message.ChainOrder.Count > 0 ? message.ChainOrder : message.NodeIds;
        var (before, after) = Workflow.Engine.Streaming.RegionErrorHandling.Around(order, failedNodeId);
        var elapsed = DateTimeOffset.UtcNow - run.StartedAt;

        // 🧯 Stage 7.8 — stages before the failed one did their part: Completed, with their counts~
        foreach (var nodeId in before)
        {
            _runningNodes.Remove(nodeId);
            _completedNodes.Add(nodeId);
            if (message.ItemCounts.TryGetValue(nodeId, out var itemCount))
            {
                _nodeOutputs[nodeId] = new Dictionary<string, object?> { ["itemCount"] = itemCount };
            }

            QueuePersistNode(nodeId, elapsed, NodeExecutionState.Completed);
            PublishNodeEvent(new NodeExecutionCompleted(nodeId, HashMap<string, object?>.Empty, _parentExecutionId, elapsed));
        }

        // ...stages after it never got their items: Skipped, saying why~
        var reason = Workflow.Engine.Streaming.RegionErrorHandling.SkipReason(failedNodeId);
        foreach (var nodeId in after)
        {
            _runningNodes.Remove(nodeId);
            if (!_completedNodes.Contains(nodeId) && _skippedNodes.Add(nodeId))
            {
                QueuePersistNode(nodeId, TimeSpan.Zero, NodeExecutionState.Skipped, skipReason: reason);
            }
        }

        _regionStops[failedNodeId] = order[^1];
        if (message.ItemRetriesExhausted)
        {
            _retryAttempts[failedNodeId] = int.MaxValue / 2;
        }

        HandleNodeFailed(new NodeExecutionFailed(failedNodeId, message.Error, _parentExecutionId, elapsed));
    }

    /// <summary>
    /// 🧯 Stage 7.8 — after continue / an error handler on a failed region stage: carry on from the
    /// region's last stage — running what follows (the default), or skipping it when the stage says so.
    /// </summary>
    private void ContinueAfterRegionStop(string failedNodeId, string regionEnd)
    {
        if (IsComplete())
        {
            ReportSuccess();
            return;
        }

        if (Workflow.Engine.Streaming.RegionErrorHandling.Flag(FindNode(failedNodeId), Workflow.Engine.Streaming.RegionErrorHandling.SkipWhatFollowsKey))
        {
            foreach (var successorId in _nodeSuccessors.GetValueOrDefault(regionEnd, new List<string>()))
            {
                TrySkipNodeDownstream(successorId);
            }

            if (IsComplete())
            {
                ReportSuccess();
            }

            return;
        }

        ExecuteReadySuccessors(regionEnd);
    }

    /// <summary>
    /// Handles a node failure — records it, then lets the shared <see cref="NodeFailureCore"/> decide
    /// (retry / continue / fail the sub-graph), honouring the node's error handling (§12.4)~ ❌.
    /// </summary>
    private void HandleNodeFailed(NodeExecutionFailed message)
    {
        var nodeId = message.NodeId;
        _runningNodes.Remove(nodeId);
        _failedNodes.Add(nodeId);

        if (_nodeActors.TryGetValue(nodeId, out var actor))
        {
            Context.Unwatch(actor);
            Context.Stop(actor);
            _nodeActors.Remove(nodeId);
        }

        _log.Error(
            message.Error,
            "❌ SubGraph {SubGraphId}: node '{NodeId}' failed: {Error}",
            _subGraphId,
            nodeId,
            message.Error.Message);

        QueuePersistNode(nodeId, message.Duration, NodeExecutionState.Failed, message.Error.Message);
        PublishNodeEvent(new NodeExecutionFailed(nodeId, ExecutionSecrets.Error(ExecutionSecrets.For(_parentExecutionId), message.Error), _parentExecutionId, message.Duration));
        _failureCore.Handle(nodeId, message.Error);
    }

    /// <summary>
    /// §12.10: a nested construct completed — apply its body's writes, then let the shared
    /// <see cref="ConstructSpawnCore"/> store its outputs, skip its body and fire its done port~ ✅🧩.
    /// </summary>
    /// <remarks>
    /// A break / continue raised inside a nested try/catch, parallel or transaction counts as raised in
    /// this body, so it reaches the nearest enclosing loop. A nested LOOP never passes them on
    /// (<see cref="LoopCompleted"/> has no flags): break binds to the innermost loop.
    /// </remarks>
    private void OnConstructCompleted(
        IReadOnlyDictionary<string, object?>? variableUpdates,
        Action complete,
        bool breakRequested = false,
        bool continueRequested = false)
    {
        if (_finished)
        {
            return;
        }

        _breakRequested |= breakRequested;
        _continueRequested |= continueRequested;
        ApplyBodyWrites(variableUpdates);
        Context.Unwatch(Sender);
        complete();
    }

    /// <summary>
    /// §12.10: a nested construct failed — treated like a node failure, so retry / continue and an
    /// enclosing try/catch (this sub-graph's owner) see it~ ❌🧩.
    /// </summary>
    private void OnConstructFailed(string constructNodeId, Exception error, IReadOnlyDictionary<string, object?>? variableUpdates)
    {
        if (_finished)
        {
            return;
        }

        ApplyBodyWrites(variableUpdates);
        Context.Unwatch(Sender);
        _constructs.OnFailed(constructNodeId);

        // The construct node itself completed before its actor ran; it is the construct that failed~
        _completedNodes.Remove(constructNodeId);
        _failedNodes.Add(constructNodeId);

        _log.Error(
            error,
            "❌ SubGraph {SubGraphId}: nested construct '{NodeId}' failed: {Error}",
            _subGraphId,
            constructNodeId,
            error.Message);

        _failureCore.Handle(constructNodeId, error);
    }

    /// <summary><see cref="NodeFailureCore"/> callback: treat the failed node as done and route on~ ⚡.</summary>
    /// <summary>
    /// 🚑 §12.7 <see cref="NodeFailureCore"/> callback: skip the failed node's downstream and run its
    /// handler path as a nested sub-graph; this body carries on~.
    /// </summary>
    private void RunErrorHandler(string nodeId, string handlerId, Exception error)
    {
        _failedNodes.Remove(nodeId);
        _completedNodes.Add(nodeId);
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
        if (_finished || !_errorHandlers.TryFinish(Sender, out _))
        {
            return;
        }

        Context.Unwatch(Sender);
        ApplyBodyWrites(message.VariableUpdates);
        if (IsComplete())
        {
            ReportSuccess();
        }
    }

    private void HandleErrorHandlerFailed(SubGraphFailed message)
    {
        if (_finished || !_errorHandlers.TryFinish(Sender, out var failedNodeId))
        {
            return;
        }

        Context.Unwatch(Sender);
        ApplyBodyWrites(message.VariableUpdates);
        ReportFailure(failedNodeId, new InvalidOperationException(
            $"The error handler for node '{failedNodeId}' failed: {message.Error.Message}",
            message.Error));
    }

    private void ContinueAfterNodeFailure(string nodeId)
    {
        _failedNodes.Remove(nodeId);
        _completedNodes.Add(nodeId);

        // 🧯 Stage 7.8 — a failed region stage carries on from the end of its region~
        if (_regionStops.Remove(nodeId, out var regionEnd))
        {
            ContinueAfterRegionStop(nodeId, regionEnd);
            return;
        }

        if (IsComplete())
        {
            ReportSuccess();
            return;
        }

        ExecuteReadySuccessors(nodeId);
    }

    /// <summary><see cref="NodeFailureCore"/> callback: record the attempt and re-run after the backoff~ 🔄.</summary>
    private void ScheduleNodeRetry(NodeFailureCore.RetryDecision retry)
    {
        _retryAttempts[retry.NodeId] = retry.Attempt;
        PublishNodeEvent(new NodeRetrying(retry.NodeId, _parentExecutionId, retry.Attempt, retry.MaxAttempts, retry.Error));
        _pendingRetries[retry.NodeId] = Context.System.Scheduler.ScheduleTellOnceCancelable(
            delay: retry.Delay,
            receiver: Self,
            message: new RetryNode(retry.NodeId, _parentExecutionId, retry.Attempt, retry.MaxAttempts),
            sender: Self);
    }

    private void HandleRetryNode(RetryNode message)
    {
        var nodeId = message.NodeId;
        _pendingRetries.Remove(nodeId);
        _failedNodes.Remove(nodeId);

        _log.Info(
            "🔄 SubGraph {SubGraphId}: retrying node {NodeId} — attempt {Attempt}/{MaxAttempts}",
            _subGraphId,
            nodeId,
            message.Attempt,
            message.MaxAttempts);

        // 🧯 Stage 7.8 — a region stage can't re-run alone: its region re-runs from the source~
        _regionStops.Remove(nodeId);
        if (FindStreamRegion(nodeId) is { } region
            && region.SourceNodeIds.FirstOrDefault() is { } sourceId
            && !string.Equals(sourceId, nodeId, StringComparison.Ordinal))
        {
            nodeId = sourceId;
        }

        ExecuteNode(nodeId);
    }

    /// <summary>
    /// Handles unexpected actor termination for a node~ .
    /// </summary>
    private void HandleTerminated(Terminated terminated)
    {
        // §12.7: a handler path stopped without reporting~
        if (_errorHandlers.TryFinish(terminated.ActorRef, out var handledNodeId))
        {
            ReportFailure(handledNodeId, new InvalidOperationException($"The error handler for node '{handledNodeId}' stopped unexpectedly."));
            return;
        }

        // 🌊 Stage 7.7: a region actor stopped without reporting~
        if (_regionActors.Remove(terminated.ActorRef, out var region))
        {
            ReportFailure(region.SourceNodeId, new Exception($"SubGraph streaming region starting at '{region.SourceNodeId}' terminated unexpectedly"));
            return;
        }

        var terminatedNodeId = _nodeActors
            .FirstOrDefault(kv => kv.Value.Equals(terminated.ActorRef)).Key;

        if (terminatedNodeId != null && _runningNodes.Contains(terminatedNodeId))
        {
            _nodeActors.Remove(terminatedNodeId);
            ReportFailure(terminatedNodeId, new Exception($"SubGraph node '{terminatedNodeId}' terminated unexpectedly"));
            return;
        }

        // §12.10: a nested construct actor stopped without reporting (a reporting one is unwatched first)~
        var constructNodeId = _constructs.RunningNodeFor(terminated.ActorRef);
        if (constructNodeId != null)
        {
            _constructs.OnFailed(constructNodeId);
            ReportFailure(constructNodeId, new Exception($"SubGraph construct '{constructNodeId}' terminated unexpectedly"));
        }
    }

    #endregion

    /// <summary>
    /// Follow-up: body nodes report started / completed / failed / retrying on the EventStream like
    /// top-level ones (the real-time bridge turns them into NodeStarted / NodeCompleted / NodeFailed),
    /// with outputs stripped and errors redacted. Not told to the parent: the construct doesn't want them~ 📡.
    /// </summary>
    private void PublishNodeEvent(object message) => Context.System.EventStream.Publish(message);

    #region Port-Aware Routing

    /// <summary>
    /// Port-aware successor routing — delegates to the shared <see cref="DispatchCore"/>~ 🎯.
    /// CopilotNote: Phase 2.2.3-followup — logic extracted from here and from WorkflowExecutor
    /// into DispatchCore; this wrapper preserves the call-site readability inside this file~ 💖.
    /// </summary>
    private void ExecuteReadySuccessors(string completedNodeId, Arr<string> activePorts = default)
        => _dispatchCore!.ExecuteReadySuccessors(completedNodeId, activePorts);

    private void TryFireSuccessor(string successorId)
        => _dispatchCore!.TryFireSuccessor(successorId);

    private void TrySkipNodeDownstream(string nodeId)
        => _dispatchCore!.TrySkipNodeDownstream(nodeId);

    #endregion

    #region Completion

    private bool IsComplete()
    {
        return _runningNodes.Count == 0 &&
               _pendingRetries.Count == 0 &&
               _constructs.RunningCount == 0 &&
               _errorHandlers.RunningCount == 0 &&
               _completedNodes.Count + _failedNodes.Count + _skippedNodes.Count >= _nodeSuccessors.Count;
    }

    /// <summary><see cref="ConstructSpawnCore"/> callback: reports success if the body is done~ ✅.</summary>
    private bool TryReportSuccess()
    {
        if (_finished)
        {
            return true;
        }

        if (!IsComplete())
        {
            return false;
        }

        ReportSuccess();
        return true;
    }

    private void ReportSuccess()
    {
        if (_finished)
        {
            return;
        }

        _finished = true;

        // Aggregate outputs from all terminal nodes (nodes with no in-scope successors)
        var outputs = new Dictionary<string, object?>();
        var terminalNodes = _nodeSuccessors.Where(kv => kv.Value.Count == 0).Select(kv => kv.Key);

        foreach (var termNodeId in terminalNodes)
        {
            if (_nodeOutputs.TryGetValue(termNodeId, out var termOutputs))
            {
                foreach (var (key, value) in termOutputs)
                {
                    outputs[$"{termNodeId}.{key}"] = value;
                }
            }
        }

        _log.Info(
            " SubGraph {SubGraphId} completed ({CompletedCount} completed, {SkippedCount} skipped)",
            _subGraphId,
            _completedNodes.Count,
            _skippedNodes.Count);

        Context.Parent.Tell(new SubGraphCompleted(_subGraphId, outputs, _breakRequested, _continueRequested, _variables.Writes));
        Context.Stop(Self);
    }

    private void ReportFailure(string? failedNodeId, Exception error)
    {
        if (_finished)
        {
            return;
        }

        _finished = true;

        // Stop all remaining running node actors (nested construct actors stop with this actor)
        foreach (var (_, actor) in _nodeActors.ToList())
        {
            Context.Unwatch(actor);
            Context.Stop(actor);
        }

        _nodeActors.Clear();

        _log.Error(
            error,
            " SubGraph {SubGraphId} failed at node '{FailedNodeId}': {Error}",
            _subGraphId,
            failedNodeId,
            error.Message);

        Context.Parent.Tell(new SubGraphFailed(_subGraphId, error, failedNodeId, _variables.Writes));
        Context.Stop(Self);
    }

    #endregion

    #region Persistence

    /// <summary>
    /// Persists a node execution record under the parent execution ID for history correlation (test 6)~ .
    /// Stamps <c>Metadata["subGraphId"]</c> so history queries can correlate sub-graph records~ 🗂️.
    /// CopilotNote: Phase 2.2.3-followup — subGraphId tagging. The Metadata dictionary is also the
    /// extensibility hook for future keys (parallelId, branchIndex, etc.)~ 💖.
    /// §12.10 follow-up: also stamps <c>Metadata["scopePath"]</c> (every construct the body runs
    /// inside, outermost first) and <c>LoopId</c> / <c>LoopIteration</c> from the innermost loop step.
    /// </summary>
    /// <summary>
    /// Applies variable writes to this body, teaching the run's redactor any new secret value first
    /// (§10.6), so later records from this or any other body hide it~ 🔒.
    /// </summary>
    private void ApplyBodyWrites(IEnumerable<KeyValuePair<string, object?>>? updates)
    {
        if (updates is null)
        {
            return;
        }

        var list = updates.ToList();
        foreach (var (name, value) in list)
        {
            ExecutionSecrets.Learn(_parentExecutionId, name, value);
        }

        _variables.Apply(list);
    }

    private void QueuePersistNode(string nodeId, TimeSpan duration, NodeExecutionState state, string? error = null, string? skipReason = null)
    {
        if (_historyRepository == null)
        {
            return;
        }

        var inputs = _nodeInputs.TryGetValue(nodeId, out var captured)
            ? new Dictionary<string, object?>(captured)
            : null;

        var outputs = _nodeOutputs.TryGetValue(nodeId, out var outCaptured)
            ? new Dictionary<string, object?>(outCaptured)
            : null;

        // Phase 2.2.3-followup: build Metadata dict, merging subGraphId + parallel context keys.
        // parallelId and branchIndex come from sentinel inputs injected by ParallelExecutionCoordinator
        // so that history queries can correlate records back to their parallel branch origin~ 🌐🗂️
        var metadataDict = new Dictionary<string, object?>();
        if (_subGraphId is not null)
        {
            metadataDict["subGraphId"] = _subGraphId;
        }

        if (_inputs.TryGetValue("__parallel_node_id__", out var parallelId) && parallelId is not null)
        {
            metadataDict["parallelId"] = parallelId;
        }

        if (_inputs.TryGetValue("__parallel_branch_index__", out var branchIdx) && branchIdx is not null)
        {
            metadataDict["branchIndex"] = branchIdx;
        }

        if (_scopePath.Count > 0)
        {
            metadataDict["scopePath"] = _scopePath;
        }

        if (skipReason is not null)
        {
            metadataDict[Workflow.Engine.Streaming.RegionErrorHandling.SkipReasonKey] = skipReason;
        }

        IReadOnlyDictionary<string, object?>? metadata = metadataDict.Count > 0 ? metadataDict : null;

        var innermostLoop = _scopePath.LastOrDefault(step => step.Kind == ScopeStep.Loop);

        // 🔒 §10.6 — hide secrets before the record leaves the engine~
        var secrets = ExecutionSecrets.For(_parentExecutionId);
        inputs = secrets.Map(inputs);
        outputs = secrets.Map(outputs);
        error = secrets.Text(error);

        var now = DateTimeOffset.UtcNow;
        var record = new NodeExecutionRecord(
            ExecutionId: _parentExecutionId,
            NodeId: nodeId,
            State: state,
            StartedAt: now.Add(-duration),
            CompletedAt: now,
            Inputs: inputs,
            Outputs: outputs,
            Error: error,
            Duration: duration,
            LoopId: innermostLoop?.NodeId,
            LoopIteration: innermostLoop?.Iteration,
            Metadata: metadata);

        Task.Run(async () =>
        {
            try
            {
                await _historyRepository.RecordNodeExecutionAsync(record).ConfigureAwait(false);
                return new NodePersisted(nodeId, true);
            }
            catch
            {
                return new NodePersisted(nodeId, false);
            }
        }).PipeTo(Self);
    }

    #endregion
}


