// <copyright file="NodeExecutor.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Actors;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Event;
using LanguageExt;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Workflow.Core.Models;
using Workflow.Engine.Messages;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Binding;

/// <summary>
/// Actor responsible for executing a single workflow node by invoking modules. ✨.
/// </summary>
/// <remarks>
/// <para>
/// The NodeExecutor is responsible for:
/// - Looking up the module from the registry
/// - Validating inputs against the module schema
/// - Creating the execution context
/// - Invoking the module's ExecuteAsync method
/// - Handling timeouts and cancellation
/// - Reporting results back to the parent WorkflowExecutor.
/// </para>
/// <para>
/// CopilotNote: This actor bridges the Akka.NET actor world with the
/// async module execution world. We use PipeTo for async operations~ .
/// </para>
/// </remarks>
public class NodeExecutor : ReceiveActor
{
    private readonly ILoggingAdapter _log;
    private readonly string _nodeId;
    private readonly NodeDefinition _nodeDefinition;
    private readonly Dictionary<string, object?> _inputs;
    private readonly Guid _executionId;
    private readonly IServiceProvider _serviceProvider;
    private readonly Stopwatch _timer = new();
    private readonly IActorLifecycleHooks _lifecycleHooks;

    /// <summary>
    /// CopilotNote: Phase 2.2.0b hierarchical cancellation — the parent executor's CTS token.
    /// When the workflow completes/fails/is cancelled, this token fires and the linked CTS
    /// (created in HandleExecute) cancels the running module too~ 🔗🛑
    /// </summary>
    private readonly CancellationToken _parentToken;

    private readonly IReadOnlyList<string>? _transactionConnectionIds;
    private readonly IReadOnlyDictionary<string, string>? _waitTypes;

    private HashMap<string, object?> _workflowVariables;

    // §10.1 — ancestors' outputs for {{nodeId.port}} binding (null = direct predecessors only).
    private UpstreamView? _upstream;
    private CancellationTokenSource? _cancellationTokenSource;
    private bool _isExecuting;

    /// <summary>
    /// Initializes a new instance of the <see cref="NodeExecutor"/> class.
    /// </summary>
    /// <param name="nodeId">The unique node ID.</param>
    /// <param name="nodeDefinition">The node definition.</param>
    /// <param name="inputs">Input values for the node.</param>
    /// <param name="executionId">The parent execution ID.</param>
    /// <param name="serviceProvider">Service provider for DI.</param>
    /// <param name="parentToken">
    /// Optional parent cancellation token (Phase 2.2.0b).
    /// When non-default, the node's own CTS is linked to this token so the parent
    /// workflow executor can cancel all in-flight nodes cooperatively~ 🔗🛑
    /// </param>
    public NodeExecutor(
        string nodeId,
        NodeDefinition nodeDefinition,
        Dictionary<string, object?> inputs,
        Guid executionId,
        IServiceProvider serviceProvider,
        CancellationToken parentToken = default,
        IReadOnlyList<string>? transactionConnectionIds = null,
        IReadOnlyDictionary<string, string>? waitTypes = null)
    {
        _log = Context.GetLogger();
        _nodeId = nodeId;
        _nodeDefinition = nodeDefinition;
        _inputs = inputs;
        _executionId = executionId;
        _serviceProvider = serviceProvider;
        _parentToken = parentToken;
        _transactionConnectionIds = transactionConnectionIds;
        _waitTypes = waitTypes;
        _lifecycleHooks = serviceProvider.GetService(typeof(IActorLifecycleHooks)) as IActorLifecycleHooks
            ?? NullActorLifecycleHooks.Instance;

        // Set up message handlers
        Receive<Execute>(HandleExecute);
        Receive<CancelExecution>(HandleCancel);
        Receive<ExecutionResult>(HandleExecutionResult);
        Receive<ReceiveTimeout>(HandleTimeout);

        _log.Debug("✨ NodeExecutor created for node {NodeId} (module: {ModuleId})", _nodeId, _nodeDefinition.ModuleId);
    }

    /// <summary>
    /// Creates Props for spawning a NodeExecutor actor.
    /// </summary>
    /// <param name="nodeId">The node ID.</param>
    /// <param name="nodeDefinition">The node definition.</param>
    /// <param name="inputs">Input values.</param>
    /// <param name="executionId">The execution ID.</param>
    /// <param name="serviceProvider">Service provider.</param>
    /// <returns>Props for actor creation.</returns>
    public static Props Props(
        string nodeId,
        NodeDefinition nodeDefinition,
        Dictionary<string, object?> inputs,
        Guid executionId,
        IServiceProvider serviceProvider)
    {
        return Akka.Actor.Props.Create(
            () => new NodeExecutor(nodeId, nodeDefinition, inputs, executionId, serviceProvider));
    }

    /// <summary>
    /// Creates Props for spawning a NodeExecutor actor with hierarchical cancellation (Phase 2.2.0b)~
    /// </summary>
    /// <param name="nodeId">The node ID.</param>
    /// <param name="nodeDefinition">The node definition.</param>
    /// <param name="inputs">Input values.</param>
    /// <param name="executionId">The execution ID.</param>
    /// <param name="serviceProvider">Service provider.</param>
    /// <param name="parentToken">Parent CTS token — when cancelled the module observes it cooperatively~ 🔗🛑</param>
    /// <param name="transactionConnectionIds">Connections whose ambient transaction this node runs inside (null = none).</param>
    /// <param name="waitTypes">The types of the workflow's waits (<see cref="ModuleExecutionContext.WaitTypes"/>).</param>
    /// <returns>Props for actor creation.</returns>
    public static Props Props(
        string nodeId,
        NodeDefinition nodeDefinition,
        Dictionary<string, object?> inputs,
        Guid executionId,
        IServiceProvider serviceProvider,
        CancellationToken parentToken,
        IReadOnlyList<string>? transactionConnectionIds = null,
        IReadOnlyDictionary<string, string>? waitTypes = null)
    {
        return Akka.Actor.Props.Create(
            () => new NodeExecutor(nodeId, nodeDefinition, inputs, executionId, serviceProvider, parentToken, transactionConnectionIds, waitTypes));
    }

    /// <summary>
    /// Handles the Execute message.
    /// Looks up the module, validates inputs, and invokes execution~ ⚡.
    /// </summary>
    private void HandleExecute(Execute message)
    {
        if (_isExecuting)
        {
            _log.Warning("⚠️ Node {NodeId} is already executing, ignoring duplicate Execute message", _nodeId);
            return;
        }

        _isExecuting = true;
        _timer.Start();

        // Phase 2.2.0b: link to parent token if provided for hierarchical cancellation~ 🔗🛑
        _cancellationTokenSource = _parentToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(_parentToken)
            : new CancellationTokenSource();

        _workflowVariables = message.Variables;
        _upstream = message.Upstream;

        _log.Info("⚡ Executing node {NodeId} (module: {ModuleId})", _nodeId, _nodeDefinition.ModuleId);

        // Set receive timeout based on node configuration (Timeout is in milliseconds)
        var timeoutMs = _nodeDefinition.Timeout ?? 30000;
        var timeout = TimeSpan.FromMilliseconds(timeoutMs);
        Context.SetReceiveTimeout(timeout);

        try
        {
            // Look up the module, honouring an optional pinned version (Phase 2.8.2 / D6) — shared with
            // streaming regions + validation via ModuleResolution (§9.4). A pinned-but-unavailable
            // version or an unregistered module (§12.5) fails the node; never fabricate a success.
            var resolution = Workflow.Modules.ModuleResolution.Resolve(_serviceProvider.GetService<IModuleRegistry>(), _nodeDefinition);
            var module = resolution.Module;
            if (module == null)
            {
                _log.Error("❌ {Error}", resolution.Error);
                SendFailure(new InvalidOperationException(resolution.Error));
                return;
            }

            _log.Debug(" Found module: {ModuleName} ({ModuleId})", module.DisplayName, module.ModuleId);

            // Bind inputs via PropertyBinder (resolves references, converts types, applies defaults).
            // ⏱️ Stage 7.9 — binding can evaluate expressions, so it runs in the node's execution
            // task, not here on the actor thread: the node's timeout covers it, and a cancel is
            // handled while it runs. Only the cheap, actor-state parts are gathered here~
            var binder = _serviceProvider.GetService<IPropertyBinder>() ?? new PropertyBinder();
            var bindingContext = BuildBindingContext();
            var plan = PrepareExecution(module, binder, bindingContext);

            // Execute the module asynchronously
            ExecuteModuleAsync(module, plan, _cancellationTokenSource.Token);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "❌ Failed to start node execution: {Error}", ex.Message);
            SendFailure(ex);
        }
    }

    /// <summary>
    /// Executes the module asynchronously and pipes result back to self.
    /// </summary>
    private void ExecuteModuleAsync(IWorkflowModule module, ExecutionPlan plan, CancellationToken cancellationToken)
    {
        var self = Self;

        Task.Run(
            async () =>
            {
                try
                {
                    // ⏱️ Stage 7.9 — bind off the actor thread (see HandleExecute)~
                    var context = await BindAndBuildContextAsync(module, plan, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();

                    var result = await module.ExecuteAsync(
                        context,
                        cancellationToken);
                    return new ExecutionResult(
                        true,
                        result,
                        null);
                }
                catch (OperationCanceledException)
                {
                    return new ExecutionResult(
                        false,
                        null,
                        new OperationCanceledException("Node execution was cancelled"));
                }
                catch (Exception ex)
                {
                    return new ExecutionResult(
                        false,
                        null,
                        ex);
                }
            },

            // Not the node's token: a task started with an already-cancelled token never runs, so
            // nothing would turn the cancel into a result and the node would never report. The body
            // checks the token itself (binding, then before the module)~
            CancellationToken.None).PipeTo(self);
    }

    /// <summary>
    /// Handles the async execution result.
    /// </summary>
    private void HandleExecutionResult(ExecutionResult result)
    {
        // ⏱️ Stage 7.9 — the node already timed out or was cancelled and reported that; a result
        // arriving afterwards (e.g. binding that finished late) must not report a second time~
        if (!_isExecuting)
        {
            _log.Debug("Node {NodeId}: ignoring a result that arrived after the node had already finished", _nodeId);
            return;
        }

        Context.SetReceiveTimeout(null); // Clear timeout
        _timer.Stop();

        if (result.Success && result.ModuleResult != null)
        {
            if (result.ModuleResult is { Success: true, Wait: { } wait })
            {
                _isExecuting = false;
                Context.Parent.Tell(new NodeWaitRequested(_nodeId, wait));
            }
            else if (result.ModuleResult.Success)
            {
                _log.Info(
                    "✅ Node {NodeId} completed successfully in {Duration}ms",
                    _nodeId,
                    _timer.ElapsedMilliseconds);

                // Build execution metrics — always capture duration from our Stopwatch,
                // but preserve any module-provided extras (MemoryBytes, CustomMetrics) ✨
                var moduleMetrics = result.ModuleResult.Metrics;
                var metrics = new ExecutionMetrics
                {
                    Duration = _timer.Elapsed,
                    MemoryBytes = moduleMetrics?.MemoryBytes,
                    CustomMetrics = moduleMetrics?.CustomMetrics,
                };

                // Attach metrics to the result so downstream consumers can see them
                var enrichedResult = result.ModuleResult with { Metrics = metrics };

                SendSuccess(
                    enrichedResult.Outputs.ToDictionary(kv => kv.Key, kv => kv.Value),
                    metrics,
                    enrichedResult.VariableUpdates,
                    enrichedResult.ActivePorts,
                    enrichedResult.Loop,
                    enrichedResult.Parallel,
                    enrichedResult.TryCatch,
                    enrichedResult.Transaction);
            }
            else
            {
                var error = result.ModuleResult.Exception
                    ?? new Exception(result.ModuleResult.ErrorMessage ?? "Module execution failed");
                _log.Error("❌ Node {NodeId} module returned failure: {Error}", _nodeId, result.ModuleResult.ErrorMessage);
                SendFailure(error);
            }
        }
        else
        {
            var error = result.Exception ?? new Exception("Unknown execution error");
            _log.Error(error, "❌ Node {NodeId} execution failed: {Error}", _nodeId, error.Message);
            SendFailure(error);
        }
    }

    /// <summary>
    /// Handles receive timeout (node took too long).
    /// </summary>
    private void HandleTimeout(ReceiveTimeout message)
    {
        _log.Error("⏰ Node {NodeId} timed out after {Duration}ms", _nodeId, _timer.ElapsedMilliseconds);
        _cancellationTokenSource?.Cancel();
        _timer.Stop();
        SendFailure(new TimeoutException($"Node {_nodeId} execution timed out"));
    }

    /// <summary>
    /// Handles cancellation request.
    /// </summary>
    private void HandleCancel(CancelExecution message)
    {
        _log.Info(" Cancelling node {NodeId}", _nodeId);
        Context.SetReceiveTimeout(null);
        _cancellationTokenSource?.Cancel();
        _timer.Stop();

        // Actor will be stopped by parent
    }

    /// <summary>
    /// Validates inputs against the module schema.
    /// Checks for missing required inputs and validates data types~ ✨.
    /// </summary>
    /// <param name="schema">The module schema to validate against.</param>
    /// <returns>List of validation error messages.</returns>
    private List<string> ValidateInputs(ModuleSchema schema)
    {
        var errors = new List<string>();

        foreach (var inputDef in schema.Inputs)
        {
            var inputName = inputDef.Name;
            var inputValue = GetInputValue(inputName);

            // Check required inputs
            if (inputDef.IsRequired)
            {
                if (inputValue == null && inputDef.DefaultValue == null)
                {
                    errors.Add($"Required input '{inputName}' is missing");
                    continue;
                }
            }

            // Skip type validation for null values (optional inputs with no value)
            if (inputValue == null)
            {
                continue;
            }

            // Validate data type compatibility
            var typeError = ValidateDataType(inputName, inputValue, inputDef.DataType);
            if (typeError != null)
            {
                errors.Add(typeError);
            }
        }

        return errors;
    }

    /// <summary>
    /// Gets an input value by name, checking both exact match and fuzzy match.
    /// Supports "nodeName.portName" format for predecessor outputs~ .
    /// </summary>
    /// <param name="inputName">The input name to find.</param>
    /// <returns>The input value or null if not found.</returns>
    private object? GetInputValue(string inputName)
    {
        // Exact match
        if (_inputs.TryGetValue(inputName, out var value))
        {
            return value;
        }

        // Fuzzy match - check for case-insensitive or suffixed keys
        var matchingKey = _inputs.Keys.FirstOrDefault(k =>
            k.Equals(inputName, StringComparison.OrdinalIgnoreCase) ||
            k.EndsWith("." + inputName, StringComparison.OrdinalIgnoreCase));

        if (matchingKey != null)
        {
            return _inputs[matchingKey];
        }

        return null;
    }

    /// <summary>
    /// Validates that an input value is compatible with the expected data type.
    /// Returns an error message if validation fails, null if valid~ .
    /// </summary>
    /// <param name="inputName">The name of the input for error messages.</param>
    /// <param name="value">The actual value.</param>
    /// <param name="expectedType">The expected data type.</param>
    /// <returns>Error message or null if valid.</returns>
    private static string? ValidateDataType(string inputName, object value, Type expectedType)
    {
        var actualType = value.GetType();

        // Exact type match
        if (expectedType.IsAssignableFrom(actualType))
        {
            return null;
        }

        // Allow object type to accept anything
        if (expectedType == typeof(object))
        {
            return null;
        }

        // Check for numeric conversions (int can become long, float can become double, etc.)
        if (IsNumericCompatible(actualType, expectedType))
        {
            return null;
        }

        // Check for string-to-primitive conversions
        if (expectedType == typeof(string))
        {
            return null; // Everything can be converted to string via ToString()
        }

        // Special handling for common type mismatches
        if (actualType == typeof(string) && CanParseFromString(expectedType))
        {
            return null; // Will be converted during execution
        }

        return $"Input '{inputName}' has type '{actualType.Name}' but expected '{expectedType.Name}'";
    }

    /// <summary>
    /// Checks if two numeric types are compatible for conversion.
    /// </summary>
    private static bool IsNumericCompatible(Type actual, Type expected)
    {
        var numericTypes = new System.Collections.Generic.HashSet<Type>
        {
            typeof(byte), typeof(sbyte),
            typeof(short), typeof(ushort),
            typeof(int), typeof(uint),
            typeof(long), typeof(ulong),
            typeof(float), typeof(double), typeof(decimal),
        };

        return numericTypes.Contains(actual) && numericTypes.Contains(expected);
    }

    /// <summary>
    /// Checks if a type can be parsed from a string representation.
    /// </summary>
    private static bool CanParseFromString(Type type)
    {
        return type == typeof(int) ||
               type == typeof(long) ||
               type == typeof(double) ||
               type == typeof(float) ||
               type == typeof(decimal) ||
               type == typeof(bool) ||
               type == typeof(DateTime) ||
               type == typeof(DateTimeOffset) ||
               type == typeof(Guid) ||
               type == typeof(TimeSpan);
    }

    /// <summary>
    /// Builds the <see cref="PropertyBindingContext"/> for the PropertyBinder.
    /// Gathers workflow variables and predecessor node outputs for reference resolution. .
    /// </summary>
    /// <remarks>
    /// CopilotNote: Variables come from the raw inputs dictionary (workflow-level),
    /// and node outputs are passed through prefixed keys like "nodeId.portName".
    /// We extract those into the structured format the binder expects! UwU .
    /// </remarks>
    private PropertyBindingContext BuildBindingContext()
    {
        // The execution's actual variables — and only those (§10.2). 💾
        // CopilotNote: Phase 3.5 (V4) moved the variable map off _inputs; the plain _inputs keys were
        // still overlaid as variables for compatibility, so an input PORT named like a declared
        // variable silently hid it. Run inputs are already a variable layer (InitialVariables), and
        // construct-body values (item / index / error) are seeded as body variables, so the overlay
        // only ever added port values — reach those with {{input…}} or {{nodeId.port}}~ ✨
        var variables = ConvertHashMapToDictionary(_workflowVariables) is { } seeded
            ? new Dictionary<string, object?>(seeded)
            : new Dictionary<string, object?>();
        var nodeOutputs = new Dictionary<string, IReadOnlyDictionary<string, object?>>();

        foreach (var (key, value) in _inputs)
        {
            var dotIndex = key.IndexOf('.', StringComparison.Ordinal);
            if (dotIndex > 0 && dotIndex < key.Length - 1)
            {
                // Looks like "nodeId.portName" — add to node outputs.
                var nodeId = key.Substring(0, dotIndex);
                var portName = key.Substring(dotIndex + 1);

                if (!nodeOutputs.TryGetValue(nodeId, out var outputs))
                {
                    var newOutputs = new Dictionary<string, object?>();
                    nodeOutputs[nodeId] = newOutputs;
                    outputs = newOutputs;
                }

                ((Dictionary<string, object?>)outputs)[portName] = value;
            }
        }

        // 🧬 §10.1 — any ancestor that has run is bindable, not just direct predecessors (whose
        // values, carried in the inputs, win). Bodies see ancestors outside their construct too.
        if (_upstream is { } upstream)
        {
            foreach (var (nodeId, outputs) in upstream.Outputs)
            {
                nodeOutputs.TryAdd(nodeId, outputs);
            }
        }

        // 🔌 HTTP-input plan D4 — the node's own gathered inputs power the {{input}} /
        // {{input.path}} template root (and the "that's an input, not a variable" hint, §10.2).
        return new PropertyBindingContext(variables, nodeOutputs, _serviceProvider, _inputs)
        {
            ExplainMissingNode = this.ExplainMissingNode,
        };
    }

    /// <summary>§10.1 — why <c>{{nodeId.port}}</c> can't resolve: not upstream, or didn't run.</summary>
    private string? ExplainMissingNode(string nodeId)
    {
        if (_upstream is not { } upstream)
        {
            return null;
        }

        return upstream.Ancestors.Any(a => string.Equals(a, nodeId, StringComparison.OrdinalIgnoreCase))
            ? $"node '{nodeId}' is upstream of this node but hasn't produced output in this run "
              + "(it was skipped, or failed and the run continued past it)."
            : $"node '{nodeId}' isn't upstream of this node — no connection path leads from it to here, so "
              + "its output isn't guaranteed to exist when this node runs. Wire it in, or pass the value "
              + "through a variable.";
    }

    /// <summary>
    /// ⏱️ Stage 7.9 — everything binding needs, gathered from actor state on the actor thread (cheap),
    /// so the binding itself can run in the execution task.
    /// </summary>
    private sealed record ExecutionPlan(
        IPropertyBinder Binder,
        PropertyBindingContext BindingContext,
        IReadOnlyDictionary<string, object?> RawInputs,
        Dictionary<string, object?> RawProperties,
        Dictionary<string, object?> Variables,
        Microsoft.Extensions.Logging.ILogger Logger);

    /// <summary>Gathers the binding inputs from actor state (runs on the actor thread).</summary>
    private ExecutionPlan PrepareExecution(IWorkflowModule module, IPropertyBinder binder, PropertyBindingContext bindingContext)
    {
        // Extract and convert properties from node definition. ⚙️
        var properties = new Dictionary<string, object?>();
        foreach (var prop in _nodeDefinition.Properties)
        {
            properties[prop.Key] = ConvertJsonElement(prop.Value);
        }

        // Get logger from service provider or create null logger
        var loggerFactory = _serviceProvider.GetService<ILoggerFactory>();
        var logger = loggerFactory?.CreateLogger($"Module.{module.ModuleId}.{_nodeId}")
            ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        return new ExecutionPlan(
            binder,
            bindingContext,
            new Dictionary<string, object?>(_inputs),
            properties,
            ConvertHashMapToDictionary(_workflowVariables),
            logger);
    }

    /// <summary>
    /// Binds the node's inputs and properties and builds the module context. ✨ Runs in the execution
    /// task (Stage 7.9), so it touches no actor state; a binding failure throws and fails the node.
    /// Expressions are awaited, not waited on, and a cancel stops them (it throws
    /// <see cref="OperationCanceledException"/>, so the node reports cancelled).
    /// </summary>
    private async Task<ModuleExecutionContext> BindAndBuildContextAsync(IWorkflowModule module, ExecutionPlan plan, CancellationToken cancellationToken)
    {
        var bindingResult = await plan.Binder.BindPropertiesAsync(plan.RawInputs, module.Schema.Inputs, plan.BindingContext, cancellationToken).ConfigureAwait(false);
        if (!bindingResult.Success)
        {
            throw new InvalidOperationException($"Input binding failed: {string.Join(", ", bindingResult.Errors)}");
        }

        // 🔗 V4 — resolve {{…}} in template-enabled properties. Properties are the designer's
        // whole editing surface, so without this every token inserted by the {{x}} picker or the
        // ƒx builder reached the module as literal text.
        var propertyBinding = await plan.Binder.BindModulePropertiesAsync(plan.RawProperties, module.Schema.Properties, plan.BindingContext, cancellationToken).ConfigureAwait(false);
        if (!propertyBinding.Success)
        {
            throw new InvalidOperationException("Property binding failed: " + string.Join(", ", propertyBinding.Errors));
        }

        return new ModuleExecutionContext
        {
            Inputs = bindingResult.BoundValues,
            Properties = new Dictionary<string, object?>(propertyBinding.BoundValues),
            Variables = plan.Variables,
            Logger = plan.Logger,
            Services = _serviceProvider,
            ExecutionId = _executionId,
            NodeId = _nodeId,
            TransactionConnectionIds = _transactionConnectionIds,
            WaitTypes = _waitTypes,
        };
    }

    /// <summary>
    /// Safely converts a LanguageExt HashMap to a regular Dictionary~ .
    /// Handles default/empty HashMaps correctly without throwing.
    /// </summary>
    private static Dictionary<string, object?> ConvertHashMapToDictionary(HashMap<string, object?> hashMap)
    {
        var dict = new Dictionary<string, object?>();
        foreach (var (key, value) in hashMap)
        {
            dict[key] = value;
        }

        return dict;
    }

    /// <summary>
    /// Converts a JsonElement to a regular .NET object.
    /// </summary>
    internal static object? ConvertJsonElement(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.TryGetInt64(out var l) ? l : element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            JsonValueKind.Array => element.EnumerateArray().Select(ConvertJsonElement).ToList(),
            JsonValueKind.Object => element.EnumerateObject()
                .ToDictionary(p => p.Name, p => ConvertJsonElement(p.Value)),
            _ => element.ToString(),
        };
    }

    /// <summary>
    /// Sends success message to parent.
    /// </summary>
    private void SendSuccess(
        Dictionary<string, object?> outputs,
        ExecutionMetrics? metrics = null,
        IReadOnlyDictionary<string, object?>? variableUpdates = null,
        IReadOnlyList<string>? activePorts = null,
        Workflow.Core.Models.LoopRequest? loop = null,
        Workflow.Core.Models.ParallelRequest? parallel = null,
        Workflow.Core.Models.TryCatchRequest? tryCatch = null,
        Workflow.Core.Models.TransactionRequest? transaction = null)
    {
        _isExecuting = false;
        Context.SetReceiveTimeout(null);

        // Phase 2.2.2: if a LoopRequest is present, send it BEFORE NodeExecutionCompleted so
        // WorkflowExecutor stores it in _pendingLoops before processing the completion~ 🔁
        if (loop != null)
        {
            Context.Parent.Tell(new NodeLoopExecutionRequested { NodeId = _nodeId, Loop = loop });
        }

        // Phase 2.2.3a: same FIFO trick for ParallelRequest — sent before completion so
        // WorkflowExecutor populates _pendingParallels in time~ 🌐
        if (parallel != null)
        {
            Context.Parent.Tell(new NodeParallelExecutionRequested { NodeId = _nodeId, Parallel = parallel });
        }

        // Phase 2.2.4: same FIFO trick for TryCatchRequest — sent before completion so
        // WorkflowExecutor populates _pendingTryCatches in time~ 🛡️
        if (tryCatch != null)
        {
            Context.Parent.Tell(new NodeTryCatchExecutionRequested { NodeId = _nodeId, TryCatch = tryCatch });
        }

        // Same FIFO trick for TransactionRequest — sent before completion so
        // WorkflowExecutor populates _pendingTransactions in time~ 💼
        if (transaction != null)
        {
            Context.Parent.Tell(new NodeTransactionExecutionRequested { NodeId = _nodeId, Transaction = transaction });
        }

        // Convert variable updates to HashMap if present~
        HashMap<string, object?>? varUpdatesHashMap = variableUpdates is { Count: > 0 }
            ? variableUpdates.ToHashMap()
            : null;

        // Convert active ports to Arr (empty = fire-all semantics)~
        var activePortsArr = activePorts is { Count: > 0 }
            ? new LanguageExt.Arr<string>(activePorts)
            : LanguageExt.Arr<string>.Empty;

        Context.Parent.Tell(new NodeExecutionCompleted(
            _nodeId,
            outputs.ToHashMap(),
            _executionId,
            _timer.Elapsed,
            metrics,
            varUpdatesHashMap,
            activePortsArr));
    }

    /// <summary>
    /// Sends failure message to parent.
    /// </summary>
    private void SendFailure(Exception error)
    {
        _isExecuting = false;
        Context.SetReceiveTimeout(null);
        _timer.Stop();

        Context.Parent.Tell(new NodeExecutionFailed(
            _nodeId,
            error,
            _executionId,
            _timer.Elapsed));
    }

    /// <summary>
    /// Lifecycle hook called when the actor is starting for the first time.
    /// Logs initialization and validates the service provider state~ ✨.
    /// </summary>
    /// <remarks>
    /// CopilotNote: PreStart runs before any message is delivered! We use it
    /// to verify the DI container has what we need and log the node config. UwU .
    /// </remarks>
    protected override void PreStart()
    {
        base.PreStart();
        _log.Info(
            " NodeExecutor initializing for node {NodeId} (module: {ModuleId}, execution: {ExecutionId})",
            _nodeId,
            _nodeDefinition.ModuleId,
            _executionId);
        _lifecycleHooks.OnPreStart(CreateLifecycleContext());
    }

    /// <summary>
    /// Lifecycle hook called before the actor restarts due to supervision.
    /// Cancels any running execution and cleans up resources~ .
    /// </summary>
    /// <remarks>
    /// <para>
    /// CopilotNote: When a NodeExecutor crashes mid-execution, we need to cancel any
    /// in-flight async work (module execution) to prevent dangling tasks. We dispose
    /// the CancellationTokenSource and reset the execution flag so PostRestart can
    /// set up a clean slate for a fresh retry. Kawaii cleanup! .
    /// </para>
    /// </remarks>
    /// <param name="reason">The exception that caused the restart.</param>
    /// <param name="message">The message being processed when the failure occurred.</param>
    protected override void PreRestart(Exception reason, object message)
    {
        _log.Warning(
            " NodeExecutor restarting for node {NodeId} due to: {Error}~ UwU",
            _nodeId,
            reason.Message);

        _lifecycleHooks.OnPreRestart(CreateLifecycleContext(), reason, message);

        // Cancel any in-flight execution to prevent dangling tasks~
        _cancellationTokenSource?.Cancel();
        _cancellationTokenSource?.Dispose();
        _cancellationTokenSource = null;

        // Clear the receive timeout
        Context.SetReceiveTimeout(null);

        _timer.Stop();

        // Call base to allow Akka to stop children (NodeExecutor has no children, but it's good form)
        base.PreRestart(reason, message);
    }

    /// <summary>
    /// Lifecycle hook called after the actor restarts.
    /// Resets execution state for a clean retry~ ✨.
    /// </summary>
    /// <remarks>
    /// CopilotNote: After restart, the constructor runs again so most fields are fresh.
    /// We just reset <c>_isExecuting</c> in case state was partially set before the crash.
    /// The parent WorkflowExecutor will re-send <see cref="Execute"/> if it wants a retry! .
    /// </remarks>
    /// <param name="reason">The exception that caused the restart.</param>
    protected override void PostRestart(Exception reason)
    {
        base.PostRestart(reason);

        _isExecuting = false;
        _timer.Reset();

        _log.Info(
            " NodeExecutor restarted for node {NodeId}. Ready for fresh execution~ ✨",
            _nodeId);

        _lifecycleHooks.OnPostRestart(CreateLifecycleContext(), reason);
    }

    /// <summary>
    /// Lifecycle hook called when the actor is stopping.
    /// Cancels running execution, disposes resources, and logs final state~ .
    /// </summary>
    /// <remarks>
    /// CopilotNote: PostStop is the last chance to release resources!
    /// We cancel the CTS, stop the timer, and log our farewell. Sayonara~ .
    /// </remarks>
    protected override void PostStop()
    {
        _timer.Stop();

        // Cancel and dispose the CTS if it's still alive~
        if (_cancellationTokenSource != null)
        {
            _cancellationTokenSource.Cancel();
            _cancellationTokenSource.Dispose();
            _cancellationTokenSource = null;
        }

        // Clear any pending receive timeout~ ⏰
        Context.SetReceiveTimeout(null);

        _log.Info(
            " NodeExecutor stopping for node {NodeId} (was executing: {WasExecuting}, elapsed: {ElapsedMs}ms)",
            _nodeId,
            _isExecuting,
            _timer.ElapsedMilliseconds);

        _lifecycleHooks.OnPostStop(CreateLifecycleContext());
        base.PostStop();
    }

    /// <summary>
    /// Creates an <see cref="ActorLifecycleContext"/> for passing to lifecycle hooks~ .
    /// </summary>
    /// <returns>A context describing this actor instance.</returns>
    private ActorLifecycleContext CreateLifecycleContext()
    {
        return new ActorLifecycleContext(
            ActorPath: Self.Path.ToString(),
            ActorType: nameof(NodeExecutor),
            Services: _serviceProvider);
    }

    /// <summary>
    /// Internal message for async execution result.
    /// </summary>
    private record ExecutionResult(bool Success, ModuleResult? ModuleResult, Exception? Exception);
}
