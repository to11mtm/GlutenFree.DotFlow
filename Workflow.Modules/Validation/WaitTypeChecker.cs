// <copyright file="WaitTypeChecker.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Validation;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Workflow.Core.Models;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Builtin.Flow;

/// <summary>
/// Checks a workflow against the types of waits: nobody could answer a wait whose type doesn't exist, and an address is of no use for a
/// type that takes no answers there.
/// </summary>
/// <remarks>Types can change while a run waits, so the store checks every answer again.</remarks>
public static class WaitTypeChecker
{
    /// <summary>The code for an address that couldn't be used.</summary>
    public const string AddressIsOffCode = "MA008";

    /// <summary>The code for a type that doesn't exist.</summary>
    public const string UnknownTypeCode = "MA009";

    /// <summary>Checks a workflow that is about to run.</summary>
    /// <param name="workflow">The workflow.</param>
    /// <param name="types">The types; <c>null</c> when this server keeps none, and so no waits.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What is wrong; both kinds stop the run.</returns>
    public static async Task<IReadOnlyList<ValidationError>> CheckAsync(WorkflowDefinition workflow, IWaitTypes? types, CancellationToken cancellationToken = default)
    {
        var used = WaitModule.TypesIn(workflow);
        if (used.Count == 0 || types is null)
        {
            return Array.Empty<ValidationError>();
        }

        var known = await types.FindAsync(used.Values.Distinct(StringComparer.Ordinal).ToList(), cancellationToken).ConfigureAwait(false);
        var errors = used
            .Where(wait => !known.ContainsKey(wait.Value))
            .Select(wait => new ValidationError(
                UnknownTypeCode, $"Node '{wait.Key}' waits for '{wait.Value}', but this server has no such type, so nobody could answer.", wait.Key, WaitModule.TypeProperty))
            .ToList();
        foreach (var node in workflow.Nodes.Where(n => n.ModuleId == SignalAddressModule.Id))
        {
            var wait = SignalAddressModule.WaitOf(node);
            if (wait is not null && used.TryGetValue(wait, out var type) && known.TryGetValue(type, out var takesAddress) && !takesAddress)
            {
                errors.Add(new ValidationError(
                    AddressIsOffCode,
                    $"Node '{node.Id}' makes an address for '{wait}', but waits of the type '{type}' can't be answered at an address.",
                    node.Id,
                    SignalAddressModule.ForProperty));
            }
        }

        foreach (var node in workflow.Nodes.Where(ApprovalModule.NeedsAddress))
        {
            if (used.TryGetValue(node.Id, out var type) && known.TryGetValue(type, out var takesAddress) && !takesAddress)
            {
                errors.Add(new ValidationError(
                    AddressIsOffCode,
                    $"Approval '{node.Id}' asks the task service, which answers at an address, but waits of the type '{type}' can't be answered there. Allow the way 'address' for the type.",
                    node.Id,
                    WaitModule.TypeProperty));
            }
        }

        return errors;
    }

    /// <summary>Adds what is wrong to the other findings of a workflow that is being saved.</summary>
    /// <param name="result">The other findings.</param>
    /// <param name="workflow">The workflow.</param>
    /// <param name="types">The types; <c>null</c> when this server keeps none.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>All findings. A type that doesn't exist yet is only a warning.</returns>
    public static async Task<ValidationResult> AddToAsync(
        ValidationResult result, WorkflowDefinition workflow, IWaitTypes? types, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        var found = (await CheckAsync(workflow, types, cancellationToken).ConfigureAwait(false)).ToLookup(e => e.Code == UnknownTypeCode);
        return ValidationResult.WithErrorsAndWarnings(
            result.Errors.Concat(found[false]).ToList(),
            result.Warnings.Concat(found[true].Select(e => new ValidationWarning(e.Code, e.Message, e.NodeId))).ToList());
    }
}
