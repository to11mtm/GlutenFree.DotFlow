// <copyright file="SignalAddressModule.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Builtin.Flow;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using LanguageExt;
using Workflow.Core.Models;
using Workflow.Modules.Abstractions;

/// <summary>
/// <c>builtin.signal-address</c>: the address at which another system answers a <see cref="WaitModule"/> of the same run.
/// </summary>
/// <remarks>It goes before the wait, so that a later step can send the address to whoever will answer.</remarks>
public sealed class SignalAddressModule : IWorkflowModule
{
    /// <summary>The module's id.</summary>
    public const string Id = "builtin.signal-address";

    /// <summary>The setting that names the waiting node.</summary>
    public const string ForProperty = "for";

    /// <summary>The output with the address.</summary>
    public const string AddressPort = "address";

    /// <inheritdoc/>
    public string ModuleId => Id;

    /// <inheritdoc/>
    public string DisplayName => "Address for an answer";

    /// <inheritdoc/>
    public string Category => "Flow Control";

    /// <inheritdoc/>
    public string Description => "Makes the address at which another system answers a wait of this run. Send it before the run waits";

    /// <inheritdoc/>
    public string Icon => "📮";

    /// <inheritdoc/>
    public Version Version => new(1, 0, 0);

    /// <inheritdoc/>
    public ModuleSchema Schema => new(
        Inputs: Arr.create(
            new PortDefinition(
                Name: "input",
                DisplayName: "Input",
                DataType: typeof(object),
                Description: "Optional. Connect a previous step to run after it",
                IsRequired: false)),
        Outputs: Arr.create(
            new PortDefinition(
                Name: AddressPort,
                DisplayName: "Address",
                DataType: typeof(string),
                Description: "Whoever has it can answer the wait once, with a POST of JSON. It is hidden in the history like a secret",
                IsRequired: false)),
        Properties: Arr.create(
            new ModulePropertyDefinition(
                Name: ForProperty,
                DisplayName: "Answers",
                DataType: typeof(string),
                Description: "The wait that this address answers",
                IsRequired: true))); // the designer knows this setting and offers the workflow's waits

    /// <summary>Reads which node an address is for.</summary>
    /// <param name="value">The setting as configured.</param>
    /// <returns>The node's id; <c>null</c> when there is none.</returns>
    public static string? WaitOf(object? value)
        => Convert.ToString(value, CultureInfo.InvariantCulture) is { } text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

    /// <summary>Reads which node an address is for.</summary>
    /// <param name="node">The node that makes the address.</param>
    /// <returns>The node's id; <c>null</c> when there is none yet.</returns>
    public static string? WaitOf(NodeDefinition node) => WaitModule.SettingOf(node, ForProperty);

    /// <summary>Lists what a node needs to know about the types of waits (<see cref="ModuleExecutionContext.WaitTypes"/>).</summary>
    /// <param name="node">The node.</param>
    /// <param name="workflow">Its workflow.</param>
    /// <returns>The types; <c>null</c> for a node that makes no address.</returns>
    public static IReadOnlyDictionary<string, string>? WaitTypesFor(NodeDefinition node, WorkflowDefinition workflow)
    {
        ArgumentNullException.ThrowIfNull(node);
        return node.ModuleId == Id ? WaitModule.TypesIn(workflow) : null;
    }

    /// <inheritdoc/>
    public ValidationResult ValidateConfiguration(IReadOnlyDictionary<string, object?> configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return WaitOf(configuration.GetValueOrDefault(ForProperty)) is null
            ? ValidationResult.Failure(new ValidationError("SIGNAL_FOR", "Choose the wait that this address answers.", PropertyName: ForProperty))
            : ValidationResult.Success();
    }

    /// <inheritdoc/>
    public async Task<ModuleResult> ExecuteAsync(ModuleExecutionContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (WaitOf(context.Properties.GetValueOrDefault(ForProperty)) is not { } wait)
        {
            return ModuleResult.Fail("Choose the wait that this address answers.");
        }

        if (context.Services.GetService(typeof(ISignalAddresses)) is not ISignalAddresses addresses)
        {
            return ModuleResult.Fail("This server can't take answers. That needs SQLite or Postgres for the run history.");
        }

        try
        {
            var address = await addresses.CreateAsync(context.ExecutionId, wait, context.WaitTypes?.GetValueOrDefault(wait), cancellationToken).ConfigureAwait(false);
            return ModuleResult.Ok(new Dictionary<string, object?> { [AddressPort] = address });
        }
        catch (InvalidOperationException ex)
        {
            return ModuleResult.Fail(ex.Message, ex);
        }
    }
}
