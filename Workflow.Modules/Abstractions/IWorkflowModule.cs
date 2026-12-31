// <copyright file="IWorkflowModule.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Abstractions;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LanguageExt;
using Microsoft.Extensions.Logging;
using Workflow.Core.Models;

/// <summary>
/// 🌸 The base interface all workflow modules must implement!
/// This is the contract for creating new modules~ UwU.
/// </summary>
/// <remarks>
/// <para>
/// CopilotNote: Module authors implement this interface to create
/// custom workflow nodes. Keep it simple and stateless for best results!.
/// </para>
/// <para>
/// Phase 1.4.1 additions: Version, ValidateConfiguration (default impl),
/// Dependencies (default impl). All have safe defaults so existing modules
/// don't break~ non-breaking is the way! 💖.
/// </para>
/// </remarks>
public interface IWorkflowModule
{
    /// <summary>
    /// Gets the unique identifier for this module type. ✨.
    /// </summary>
    public string ModuleId { get; }

    /// <summary>
    /// Gets the display name shown in the UI. 🎨.
    /// </summary>
    public string DisplayName { get; }

    /// <summary>
    /// Gets the category for organizing in the module palette. 📁.
    /// </summary>
    public string Category { get; }

    /// <summary>
    /// Gets the description of what this module does. 📝.
    /// </summary>
    public string Description { get; }

    /// <summary>
    /// Gets the icon identifier (emoji or icon name). 🖼️.
    /// </summary>
    public string Icon { get; }

    /// <summary>
    /// Gets the version of this module for compatibility tracking. 🏷️.
    /// </summary>
    /// <remarks>
    /// CopilotNote: Used for side-by-side versioning (Phase 2.8) and
    /// schema compatibility checks. Every module should declare a version! ✨.
    /// </remarks>
    public Version Version { get; }

    /// <summary>
    /// Gets the input/output schema for this module. 📋
    /// Uses the unified ModuleSchema from Workflow.Core.Models.
    /// </summary>
    public ModuleSchema Schema { get; }

    /// <summary>
    /// Gets the list of module IDs this module depends on. 🔗.
    /// </summary>
    /// <remarks>
    /// CopilotNote: This is a stub for future dependency resolution (Phase 2.8).
    /// Modules CAN declare deps now, but resolution logic comes later~ 💖
    /// Default returns empty — most modules have no deps!.
    /// </remarks>
    public IReadOnlyList<string> Dependencies => Array.Empty<string>();

    /// <summary>
    /// Validates the given configuration before execution. ✅
    /// Override this to add custom validation logic for your module's properties!.
    /// </summary>
    /// <param name="configuration">The configuration dictionary to validate.</param>
    /// <returns>A <see cref="ValidationResult"/> indicating if the config is valid.</returns>
    /// <remarks>
    /// CopilotNote: The default implementation returns success — modules only
    /// need to override this if they have specific config validation needs.
    /// Called by ModuleValidator (Phase 1.4.3) and optionally by NodeExecutor~ 🎯.
    /// </remarks>
    public ValidationResult ValidateConfiguration(IReadOnlyDictionary<string, object?> configuration)
        => ValidationResult.Success();

    /// <summary>
    /// Execute the module's logic! This is where the magic happens~ ✨.
    /// </summary>
    /// <param name="context">Execution context with inputs and services.</param>
    /// <param name="cancellationToken">Cancellation token for graceful shutdown.</param>
    /// <returns>The execution result with outputs.</returns>
    public Task<ModuleResult> ExecuteAsync(
        ModuleExecutionContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 📦 Context provided to modules during execution.
/// </summary>
public record ModuleExecutionContext
{
    /// <summary>
    /// Gets the input values from connected ports. 📥.
    /// </summary>
    public required IReadOnlyDictionary<string, object?> Inputs { get; init; }

    /// <summary>
    /// Gets the configured property values. ⚙️.
    /// </summary>
    public required IReadOnlyDictionary<string, object?> Properties { get; init; }

    /// <summary>
    /// Gets the workflow-level variables. 🔧.
    /// </summary>
    public required IReadOnlyDictionary<string, object?> Variables { get; init; }

    /// <summary>
    /// Gets the logger for this module execution. 📝.
    /// </summary>
    public required ILogger Logger { get; init; }

    /// <summary>
    /// Gets the service provider for dependency injection. 💉.
    /// </summary>
    public required IServiceProvider Services { get; init; }

    /// <summary>
    /// Gets the unique execution ID for tracing. 🔍.
    /// </summary>
    public required Guid ExecutionId { get; init; }

    /// <summary>
    /// Gets the node instance ID within the workflow. 🆔.
    /// </summary>
    public required string NodeId { get; init; }

    /// <summary>
    /// Gets the named connections whose ambient transaction this node runs inside (null = it runs in no
    /// transaction body). Set by the engine, not visible to the workflow. A database node that asks for
    /// one of these and finds no ambient connection must fail rather than open its own. 💼.
    /// </summary>
    public IReadOnlyCollection<string>? TransactionConnectionIds { get; init; }

    /// <summary>
    /// Gets the types of the workflow's waits, by the id of the waiting node. The engine sets it for nodes that make addresses for
    /// answers; for others, and when no wait has a type, it is <c>null</c>.
    /// </summary>
    public IReadOnlyDictionary<string, string>? WaitTypes { get; init; }
}

/// <summary>
/// 📊 Metrics captured during module execution.
/// </summary>
/// <remarks>
/// CopilotNote: NodeExecutor auto-populates Duration via Stopwatch.
/// Modules can optionally set MemoryBytes and CustomMetrics themselves
/// for richer observability! Phase 4 monitoring feeds from these~ ✨.
/// </remarks>
public record ExecutionMetrics
{
    /// <summary>
    /// Gets how long the module took to execute. ⏱️.
    /// </summary>
    public required TimeSpan Duration { get; init; }

    /// <summary>
    /// Gets the optional memory usage in bytes during execution. 🧠.
    /// </summary>
    public long? MemoryBytes { get; init; }

    /// <summary>
    /// Gets an optional extensible bag of custom metrics. 📦.
    /// </summary>
    /// <remarks>
    /// CopilotNote: Use this for module-specific metrics like
    /// "rows_processed", "api_calls_made", etc. Phase 4 dashboards
    /// will aggregate these per-module~ 💖.
    /// </remarks>
    public HashMap<string, object>? CustomMetrics { get; init; }

    /// <summary>
    /// Creates an <see cref="ExecutionMetrics"/> with just a duration. ⏱️.
    /// </summary>
    /// <param name="duration">The execution duration.</param>
    /// <returns>A new <see cref="ExecutionMetrics"/> instance.</returns>
    public static ExecutionMetrics FromDuration(TimeSpan duration)
        => new() { Duration = duration };
}

/// <summary>
/// 🎯 Result of module execution.
/// </summary>
public record ModuleResult
{
    /// <summary>
    /// Gets whether the execution was successful.
    /// </summary>
    public bool Success { get; init; }

    /// <summary>
    /// Gets the output values.
    /// </summary>
    public IReadOnlyDictionary<string, object?> Outputs { get; init; } = new Dictionary<string, object?>();

    /// <summary>
    /// Gets the error message if failed.
    /// </summary>
    public string? ErrorMessage { get; init; }

    /// <summary>
    /// Gets the exception if failed.
    /// </summary>
    public Exception? Exception { get; init; }

    /// <summary>
    /// Gets the execution metrics (duration, memory, custom). 📊.
    /// </summary>
    /// <remarks>
    /// CopilotNote: This is auto-populated by NodeExecutor with at least Duration.
    /// Modules can also set their own metrics via the Ok overload~ ✨.
    /// </remarks>
    public ExecutionMetrics? Metrics { get; init; }

    /// <summary>
    /// Gets the workflow variable mutations requested by this module execution. 💾.
    /// </summary>
    /// <remarks>
    /// <para>
    /// CopilotNote: Modules cannot mutate <see cref="ModuleExecutionContext.Variables"/> directly
    /// because it's read-only. Instead, modules return variable updates here and the engine
    /// (<c>NodeExecutor</c> → <c>WorkflowExecutor</c>) applies them to the execution context
    /// so downstream nodes see the updated values~ 🔄.
    /// </para>
    /// <para>
    /// This is the mechanism that powers <c>SetVariableModule</c> (builtin.setvariable).
    /// Any module can use it — just return a dictionary of name→value pairs to merge! 💖.
    /// </para>
    /// </remarks>
    public IReadOnlyDictionary<string, object?>? VariableUpdates { get; init; }

    /// <summary>
    /// Gets the output ports to activate for downstream routing. 🎯
    /// </summary>
    /// <remarks>
    /// <para>
    /// CopilotNote: This is the Phase 2.2.0a port-aware routing primitive~ ✨
    /// When null or empty, the engine fires ALL outgoing connections (legacy/default behaviour —
    /// backwards compatible with every Phase 1 module).
    /// When non-empty, only connections whose <c>SourcePortName</c> appears in this collection
    /// are activated; all other outgoing connections are skipped (downstream nodes are marked
    /// <see cref="NodeExecutionState.Skipped"/> and their successors are recursively skipped too).
    /// </para>
    /// <para>
    /// Used by: <c>builtin.condition</c> (true/false), <c>builtin.switch</c> (case ports),
    /// <c>builtin.loop.foreach</c> (loopBody/done), <c>builtin.parallel</c> (branchN), etc.
    /// Regular modules never need to set this — leave null for fire-all semantics~ 💖.
    /// </para>
    /// </remarks>
    public IReadOnlyList<string>? ActivePorts { get; init; }

    /// <summary>
    /// Creates a successful result with outputs.
    /// </summary>
    /// <param name="outputs">The output values.</param>
    /// <returns>A successful ModuleResult.</returns>
    public static ModuleResult Ok(Dictionary<string, object?> outputs)
        => new() { Success = true, Outputs = outputs };

    /// <summary>
    /// Creates a successful result with outputs and execution metrics. 📊.
    /// </summary>
    /// <param name="outputs">The output values.</param>
    /// <param name="metrics">Execution metrics (duration, memory, custom).</param>
    /// <returns>A successful ModuleResult with metrics.</returns>
    public static ModuleResult Ok(Dictionary<string, object?> outputs, ExecutionMetrics metrics)
        => new() { Success = true, Outputs = outputs, Metrics = metrics };

    /// <summary>
    /// Creates a successful result with outputs and variable updates. 💾.
    /// </summary>
    /// <param name="outputs">The output values.</param>
    /// <param name="variableUpdates">Workflow variable mutations to apply after this node completes.</param>
    /// <returns>A successful ModuleResult with variable updates.</returns>
    public static ModuleResult Ok(
        Dictionary<string, object?> outputs,
        Dictionary<string, object?> variableUpdates)
        => new() { Success = true, Outputs = outputs, VariableUpdates = variableUpdates };

    /// <summary>
    /// Creates a successful result with outputs, metrics, and variable updates. 📊💾.
    /// </summary>
    /// <param name="outputs">The output values.</param>
    /// <param name="metrics">Execution metrics (duration, memory, custom).</param>
    /// <param name="variableUpdates">Workflow variable mutations to apply after this node completes.</param>
    /// <returns>A successful ModuleResult with metrics and variable updates.</returns>
    public static ModuleResult Ok(
        Dictionary<string, object?> outputs,
        ExecutionMetrics metrics,
        Dictionary<string, object?> variableUpdates)
        => new() { Success = true, Outputs = outputs, Metrics = metrics, VariableUpdates = variableUpdates };

    /// <summary>
    /// Creates a failed result with error message.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="ex">Optional exception.</param>
    /// <returns>A failed ModuleResult.</returns>
    public static ModuleResult Fail(string message, Exception? ex = null)
        => new() { Success = false, ErrorMessage = message, Exception = ex };

    /// <summary>
    /// Gets the loop execution request emitted by loop modules (<c>builtin.loop.foreach</c>,
    /// <c>builtin.loop.while</c>).
    /// When non-null, <c>WorkflowExecutor</c> spawns a <c>LoopExecutorActor</c>
    /// to drive all iterations — the module stays declarative~ 🔁.
    /// </summary>
    /// <remarks>
    /// CopilotNote: Phase 2.2.2 — set via <see cref="WithLoop"/>. Engine checks this
    /// in NodeExecutionCompleted and delegates iteration to LoopExecutorActor~ 💖.
    /// </remarks>
    public LoopRequest? Loop { get; init; }

    /// <summary>
    /// Creates a successful result with selective port activation for routing~ 🎯
    /// </summary>
    /// <param name="outputs">The output values.</param>
    /// <param name="activePorts">Which output ports to fire (null/empty = fire all).</param>
    /// <returns>A successful ModuleResult with port-aware routing.</returns>
    /// <remarks>
    /// CopilotNote: Use this overload for control-flow modules (condition, switch, loop).
    /// The engine will only activate connections whose SourcePortName is in <paramref name="activePorts"/>.
    /// Branches not in the list will have their downstream nodes marked as Skipped~ 🌸.
    /// </remarks>
    public static ModuleResult WithActivePorts(
        Dictionary<string, object?> outputs,
        IReadOnlyList<string> activePorts)
        => new() { Success = true, Outputs = outputs, ActivePorts = activePorts };

    /// <summary>
    /// Gets the request to wait. When set, the node doesn't complete now: the engine completes it when the answer or the
    /// deadline comes. The other parts of the result are ignored.
    /// </summary>
    public WaitRequest? Wait { get; init; }

    /// <summary>Creates a result that makes the node wait for an answer or a deadline.</summary>
    /// <param name="wait">What to wait for.</param>
    /// <returns>The result.</returns>
    public static ModuleResult WithWait(WaitRequest wait)
        => new() { Success = true, Wait = wait };

    /// <summary>
    /// Creates a successful result that requests loop execution by the engine~ 🔁✨
    /// </summary>
    /// <param name="outputs">Initial outputs (e.g. collection metadata).</param>
    /// <param name="loop">The loop specification (items, ports, limits, optional condition).</param>
    /// <returns>A ModuleResult with a LoopRequest for the engine to process.</returns>
    /// <remarks>
    /// CopilotNote: Phase 2.2.2 — use this in ForEachModule / WhileModule.
    /// WorkflowExecutor detects Loop != null and spawns LoopExecutorActor~ 🌸.
    /// </remarks>
    public static ModuleResult WithLoop(Dictionary<string, object?> outputs, LoopRequest loop)
        => new() { Success = true, Outputs = outputs, Loop = loop };

    /// <summary>
    /// Gets the parallel fan-out request emitted by the <c>builtin.parallel</c> module~ 🌐✨
    /// When non-null, <c>WorkflowExecutor</c> spawns a <c>ParallelExecutionCoordinator</c>
    /// to drive all branches concurrently.
    /// </summary>
    /// <remarks>
    /// CopilotNote: Phase 2.2.3a — set via <see cref="WithParallel"/>. Engine checks this
    /// in NodeExecutionCompleted and delegates branch fan-out to ParallelExecutionCoordinator~ 💖.
    /// </remarks>
    public ParallelRequest? Parallel { get; init; }

    /// <summary>
    /// Creates a successful result that requests parallel branch execution by the engine~ 🌐✨
    /// </summary>
    /// <param name="outputs">Initial outputs (typically empty for fan-out modules).</param>
    /// <param name="parallel">The parallel specification (branch ports, concurrency, fail-fast).</param>
    /// <returns>A ModuleResult with a ParallelRequest for the engine to process.</returns>
    /// <remarks>
    /// CopilotNote: Phase 2.2.3a — use this in ParallelModule.
    /// WorkflowExecutor detects Parallel != null and spawns ParallelExecutionCoordinator~ 🌸.
    /// </remarks>
    public static ModuleResult WithParallel(Dictionary<string, object?> outputs, ParallelRequest parallel)
        => new() { Success = true, Outputs = outputs, Parallel = parallel };

    /// <summary>
    /// Creates a result that signals loop break to parent LoopExecutorActor~ ⏹️
    /// </summary>
    /// <remarks>
    /// CopilotNote: Phase 2.2.2 — BreakModule returns this. The sentinel output key
    /// <c>__loop_break__</c> is detected by SubGraphExecutor and propagated via
    /// SubGraphCompleted.BreakRequested~ 💖.
    /// </remarks>
    public static ModuleResult Break()
        => Ok(new Dictionary<string, object?> { ["__loop_break__"] = true });

    /// <summary>
    /// Creates a result that signals loop continue (skip rest of current iteration)~ ⏭️
    /// </summary>
    /// <remarks>
    /// CopilotNote: Phase 2.2.2 — ContinueModule returns this. Detected via
    /// <c>__loop_continue__</c> sentinel key in SubGraphCompleted.ContinueRequested~ 💖.
    /// </remarks>
    public static ModuleResult Continue()
        => Ok(new Dictionary<string, object?> { ["__loop_continue__"] = true });

    /// <summary>
    /// Gets the try/catch execution request emitted by the <c>builtin.trycatch</c> module~ 🛡️✨
    /// When non-null, <c>WorkflowExecutor</c> spawns a <c>TryCatchExecutorActor</c>
    /// to orchestrate the try → catch? → finally? sequence.
    /// </summary>
    /// <remarks>
    /// CopilotNote: Phase 2.2.4 — set via <see cref="WithTryCatch"/>. Engine checks this
    /// in NodeExecutionCompleted and delegates the sequence to TryCatchExecutorActor~ 💖.
    /// </remarks>
    public TryCatchRequest? TryCatch { get; init; }

    /// <summary>
    /// Gets the transaction execution request emitted by the <c>builtin.database.transaction</c> module~ 💼✨
    /// When non-null, <c>WorkflowExecutor</c> spawns a <c>TransactionExecutorActor</c>
    /// to orchestrate the transaction body and commit/rollback routing.
    /// </summary>
    /// <remarks>
    /// CopilotNote: Set via <see cref="WithTransaction"/>. Engine checks this
    /// in NodeExecutionCompleted and delegates the body to TransactionExecutorActor~ 💖.
    /// </remarks>
    public TransactionRequest? Transaction { get; init; }

    /// <summary>
    /// Creates a successful result that requests try/catch execution by the engine~ 🛡️✨
    /// </summary>
    /// <param name="outputs">Initial outputs (typically empty for trycatch modules).</param>
    /// <param name="tryCatch">The try/catch specification (ports, rethrow, catchTypes).</param>
    /// <returns>A ModuleResult with a TryCatchRequest for the engine to process.</returns>
    /// <remarks>
    /// CopilotNote: Phase 2.2.4 — use this in TryCatchModule.
    /// WorkflowExecutor detects TryCatch != null and spawns TryCatchExecutorActor~ 🌸.
    /// </remarks>
    public static ModuleResult WithTryCatch(Dictionary<string, object?> outputs, TryCatchRequest tryCatch)
        => new() { Success = true, Outputs = outputs, TryCatch = tryCatch };

    /// <summary>
    /// Creates a successful result that requests transaction execution by the engine~ 💼✨
    /// </summary>
    /// <param name="outputs">Initial outputs (typically empty for transaction modules).</param>
    /// <param name="transaction">The transaction specification (ports, connection, isolation, timeout).</param>
    /// <returns>A ModuleResult with a TransactionRequest for the engine to process.</returns>
    /// <remarks>
    /// CopilotNote: Use this in DatabaseTransactionModule structural mode.
    /// WorkflowExecutor detects Transaction != null and spawns TransactionExecutorActor~ 🌸.
    /// </remarks>
    public static ModuleResult WithTransaction(Dictionary<string, object?> outputs, TransactionRequest transaction)
        => new() { Success = true, Outputs = outputs, Transaction = transaction };
}
