// <copyright file="PassThroughModule.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Builtin;

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LanguageExt;
using Microsoft.Extensions.Logging;
using Workflow.Core.Models;
using Workflow.Modules.Abstractions;

/// <summary>
/// 🔄 Hands its input on unchanged, on <c>output</c>.
/// Useful for testing data flow and as a placeholder step~ ✨.
/// </summary>
/// <remarks>
/// <para>
/// By default it also hands on whatever else it was given by name: the run's inputs, and the item
/// and index inside a loop. <c>passOn = inputOnly</c> leaves those out.
/// </para>
/// <para>
/// It never hands on what the engine adds to a node's inputs: <c>__incomingBranches__</c>,
/// <c>__incomingBranchMeta__</c> and the <c>nodeId.port</c> copies of earlier nodes' outputs. The next
/// node gets them again, together with this node's outputs, so repeating them doubled the stored
/// history with each pass-through in a row. A run input with a dot inside its name looks like such a
/// copy, here and to the engine's own binding, and isn't handed on either.
/// </para>
/// </remarks>
public class PassThroughModule : IWorkflowModule
{
    private const string PassOnProperty = "passOn";
    private const string PassOnAll = "all";
    private const string PassOnInputOnly = "inputOnly";

    /// <inheritdoc />
    public string ModuleId => "builtin.passthrough";

    /// <inheritdoc />
    public string DisplayName => "Pass Through";

    /// <inheritdoc />
    public string Category => "Utilities";

    /// <inheritdoc />
    public string Description => "Passes its input through to its output unchanged. Useful for debugging and testing.";

    /// <inheritdoc />
    public string Icon => "🔄";

    /// <inheritdoc />
    public Version Version => new(1, 0, 0);

    /// <inheritdoc />
    public ModuleSchema Schema => new(
        Inputs: Arr.create(
            new PortDefinition(
                Name: "input",
                DisplayName: "Input",
                DataType: typeof(object),
                Description: "Any value to pass through",
                IsRequired: false)),
        Outputs: Arr.create(
            new PortDefinition(
                Name: "output",
                DisplayName: "Output",
                DataType: typeof(object),
                Description: "The same value as input",
                IsRequired: false)),
        Properties: Arr.create(
            new ModulePropertyDefinition(
                Name: PassOnProperty,
                DisplayName: "Pass On",
                DataType: typeof(string),
                Description: "all (default): the input, plus the run's inputs and a loop's item and index / inputOnly: just the input",
                IsRequired: false,
                DefaultValue: PassOnAll,
                EditorType: PropertyEditorType.Dropdown,
                AllowedValues: Arr.create<object>(PassOnAll, PassOnInputOnly))));

    /// <inheritdoc />
    public ValidationResult ValidateConfiguration(IReadOnlyDictionary<string, object?> configuration)
    {
        if (configuration.TryGetValue(PassOnProperty, out var raw) && raw is string value
            && !string.IsNullOrWhiteSpace(value)
            && !string.Equals(value, PassOnAll, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(value, PassOnInputOnly, StringComparison.OrdinalIgnoreCase))
        {
            return ValidationResult.Failure(new ValidationError(
                "INVALID_PASS_ON",
                $"'{PassOnProperty}' must be {PassOnAll} or {PassOnInputOnly} (got '{value}')",
                PropertyName: PassOnProperty));
        }

        return ValidationResult.Success();
    }

    /// <inheritdoc />
    public Task<ModuleResult> ExecuteAsync(
        ModuleExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        context.Logger.LogInformation("🔄 PassThrough module executing for node {NodeId}", context.NodeId);

        var inputOnly = context.Properties.TryGetValue(PassOnProperty, out var passOn)
            && string.Equals(passOn as string, PassOnInputOnly, StringComparison.OrdinalIgnoreCase);

        var outputs = new Dictionary<string, object?>();
        foreach (var (key, value) in context.Inputs)
        {
            if (IsAddedByEngine(key) || (inputOnly && key != "input"))
            {
                continue;
            }

            outputs[key] = value;
            context.Logger.LogDebug("  📥 {Key} = {Value}", key, value);
        }

        outputs["output"] = context.Inputs.TryGetValue("input", out var input) ? input : null;

        context.Logger.LogInformation("✅ PassThrough module completed with {OutputCount} outputs", outputs.Count);

        return Task.FromResult(ModuleResult.Ok(outputs));
    }

    // The same rule by which NodeExecutor takes an input for "nodeId.port". The connected nodes' ids
    // wouldn't be enough: in a loop, the outputs of earlier rounds come back under the body's ids~
    private static bool IsAddedByEngine(string key)
    {
        if (key is "__incomingBranches__" or "__incomingBranchMeta__")
        {
            return true;
        }

        var dot = key.IndexOf('.', StringComparison.Ordinal);
        return dot > 0 && dot < key.Length - 1;
    }
}
