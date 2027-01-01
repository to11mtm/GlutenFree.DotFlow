// <copyright file="MessageTriggerChecker.cs" company="GlutenFree">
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

/// <summary>Checks the step that receives messages: one for each workflow, at its start, and with a source that exists.</summary>
public static class MessageTriggerChecker
{
    /// <summary>The code for a source that can't start the workflow.</summary>
    public const string SourceCode = "MA010";

    /// <summary>The code for a step in the wrong place.</summary>
    public const string PlaceCode = "MA011";

    /// <summary>Checks where the step is.</summary>
    /// <param name="workflow">The workflow.</param>
    /// <returns>The errors.</returns>
    public static IReadOnlyList<ValidationError> Check(WorkflowDefinition workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        var steps = workflow.Nodes.Where(n => n.ModuleId == MessageTrigger.ModuleId).ToList();
        return steps.Skip(1)
            .Select(n => new ValidationError(PlaceCode, $"Node '{n.Id}' is a second step that receives messages. A workflow can have one.", n.Id))
            .Concat(steps
                .Where(n => workflow.Connections.Exists(c => c.TargetNodeId == n.Id))
                .Select(n => new ValidationError(PlaceCode, $"Node '{n.Id}' receives the message that starts the workflow, so nothing can come before it.", n.Id)))
            .ToList();
    }

    /// <summary>Adds what is wrong with the source to the other findings of a workflow that is being saved. It is only a warning: the source can be added later.</summary>
    /// <param name="result">The other findings.</param>
    /// <param name="workflow">The workflow.</param>
    /// <param name="sources">The sources; <c>null</c> when this server keeps none.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>All findings.</returns>
    public static async Task<ValidationResult> AddToAsync(
        ValidationResult result, WorkflowDefinition workflow, IMessageSources? sources, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (MessageTrigger.SourceOf(workflow) is not { } source)
        {
            return result;
        }

        var problem = sources is null
            ? "This server's store keeps no message sources. That needs SQLite, Postgres or SQL Server for the run history."
            : await sources.ProblemOfAsync(source, workflow.Id, cancellationToken).ConfigureAwait(false);
        return problem is null
            ? result
            : ValidationResult.WithErrorsAndWarnings(
                result.Errors.ToList(),
                result.Warnings.Append(new ValidationWarning(SourceCode, $"No message starts this workflow: {problem}", MessageTrigger.StepOf(workflow)!.Id)).ToList());
    }
}
