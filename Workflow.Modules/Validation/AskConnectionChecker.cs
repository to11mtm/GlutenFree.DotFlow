// <copyright file="AskConnectionChecker.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Validation;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Workflow.Core.Models;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Builtin.Flow;

/// <summary>Checks the connections that approvals ask through.</summary>
public static class AskConnectionChecker
{
    /// <summary>The code for a connection that can't be used.</summary>
    public const string Code = "MA012";

    /// <summary>Adds what is wrong to the other findings of a workflow that is being saved. It is only a warning: the connection can be added later.</summary>
    /// <param name="result">The other findings.</param>
    /// <param name="workflow">The workflow.</param>
    /// <param name="sender">The connections; <c>null</c> when this server has none.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>All findings.</returns>
    public static async Task<ValidationResult> AddToAsync(
        ValidationResult result, WorkflowDefinition workflow, IQuestionSender? sender, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(workflow);
        var warnings = result.Warnings.ToList();
        foreach (var node in workflow.Nodes)
        {
            if (ApprovalModule.ConnectionOf(node) is { } connection)
            {
                var problem = sender is null
                    ? "This server's store keeps no message connections. That needs SQLite, Postgres or SQL Server for the run history."
                    : await sender.ProblemOfAsync(ApprovalModule.AskByOf(node), connection, workflow.Id, cancellationToken).ConfigureAwait(false);
                if (problem is not null)
                {
                    warnings.Add(new ValidationWarning(Code, $"Approval '{node.Id}' can't ask: {problem}", node.Id));
                }
            }
        }

        return warnings.Count == result.Warnings.Count() ? result : ValidationResult.WithErrorsAndWarnings(result.Errors.ToList(), warnings);
    }
}
