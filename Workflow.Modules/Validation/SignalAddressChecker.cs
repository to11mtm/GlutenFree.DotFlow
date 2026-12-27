// <copyright file="SignalAddressChecker.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Validation;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Workflow.Core.Models;
using Workflow.Modules.Builtin.Flow;

/// <summary>
/// An address must be for a wait of the same workflow. Otherwise answers would be taken and never used, and the run would wait
/// until its deadline.
/// </summary>
public static class SignalAddressChecker
{
    /// <summary>The error code.</summary>
    public const string Code = "MA007";

    /// <summary>Checks a workflow.</summary>
    /// <param name="workflow">The workflow.</param>
    /// <returns>An error for each address that is for something else. A missing setting is the module's to report.</returns>
    public static IReadOnlyList<ValidationError> Check(WorkflowDefinition workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        var errors = new List<ValidationError>();
        foreach (var node in workflow.Nodes.Where(n => n.ModuleId == SignalAddressModule.Id))
        {
            var wait = node.Properties.Find(SignalAddressModule.ForProperty).Match(
                Some: v => v.ValueKind == JsonValueKind.Null ? null : SignalAddressModule.WaitOf(v),
                None: () => null);
            if (wait is not null && !workflow.Nodes.Exists(n => n.Id == wait && n.ModuleId == WaitModule.Id))
            {
                errors.Add(new ValidationError(
                    Code, $"Node '{node.Id}' makes an address for '{wait}', which isn't a wait of this workflow.", node.Id, SignalAddressModule.ForProperty));
            }
        }

        return errors;
    }
}
