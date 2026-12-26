// <copyright file="WaitPlacementChecker.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Validation;

using System;
using System.Collections.Generic;
using System.Linq;
using Workflow.Core.Models;
using Workflow.Modules.Builtin.Flow;

/// <summary>
/// A wait must be at the top level of the workflow. Inside a loop, a parallel branch, a try/catch, a transaction or an
/// error handler path the progress isn't saved, so the run couldn't be put aside there.
/// </summary>
/// <remarks>
/// The bodies are worked out as the engine does it: everything that can be reached from a body port. If this
/// check misses something, the engine still fails the node.
/// </remarks>
public static class WaitPlacementChecker
{
    /// <summary>The error code.</summary>
    public const string Code = "MA006";

    /// <summary>Checks a workflow.</summary>
    /// <param name="workflow">The workflow.</param>
    /// <returns>An error for each wait that is in the wrong place.</returns>
    public static IReadOnlyList<ValidationError> Check(WorkflowDefinition workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        var waits = workflow.Nodes.Where(n => n.ModuleId == WaitModule.Id).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        if (waits.Count == 0)
        {
            return Array.Empty<ValidationError>();
        }

        var errors = new Dictionary<string, ValidationError>(StringComparer.Ordinal);
        void Report(IEnumerable<string> scope, string where)
        {
            foreach (var id in scope.Where(waits.Contains))
            {
                errors.TryAdd(id, new ValidationError(
                    Code, $"Node '{id}' waits inside {where}. A wait works only at the top level of a workflow.", id));
            }
        }

        foreach (var node in workflow.Nodes)
        {
            if (BodyPort(node) is not { } isBody)
            {
                continue;
            }

            var entries = workflow.Connections.Where(c => c.SourceNodeId == node.Id && isBody(c.SourcePortName)).Select(c => c.TargetNodeId);
            Report(Reachable(workflow, node.Id, entries), $"the body of '{node.Id}'");
        }

        var handlers = workflow.Nodes.Select(n => n.ErrorHandling?.ErrorNodeId).Append(workflow.ErrorHandling?.ErrorNodeId)
            .Where(id => id is not null && workflow.Nodes.Exists(n => n.Id == id)).Select(id => id!).Distinct(StringComparer.Ordinal);
        foreach (var handler in handlers)
        {
            Report(HandlerPath(workflow, handler), $"the error handler path of '{handler}'");
        }

        return errors.Values.ToList();
    }

    // Which output ports of a construct start its body; null for any other node.
    private static Func<string, bool>? BodyPort(NodeDefinition node)
    {
        switch (node.ModuleId)
        {
            case "builtin.loop.foreach" or "builtin.loop.while":
                return port => port == "loopBody";
            case "builtin.fanout":
                return port => port == "branch";
            case "builtin.trycatch":
                return port => port is "try" or "catch" or "finally";
            case "builtin.database.transaction":
                return port => port == "transactionBody";
            case "builtin.parallel":
                // Its branches have the names the author gave them.
                var done = node.Properties.Find("donePort").Match(
                    Some: v => v.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString()!.Trim() : "done",
                    None: () => "done");
                return port => port != done;
            default:
                return null;
        }
    }

    private static System.Collections.Generic.HashSet<string> Reachable(WorkflowDefinition workflow, string owner, IEnumerable<string> entries)
    {
        var scope = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(entries);
        while (queue.TryDequeue(out var id))
        {
            if (id == owner || !scope.Add(id))
            {
                continue;
            }

            foreach (var connection in workflow.Connections.Where(c => c.SourceNodeId == id))
            {
                queue.Enqueue(connection.TargetNodeId);
            }
        }

        return scope;
    }

    // The handler and what can be reached only through it.
    private static System.Collections.Generic.HashSet<string> HandlerPath(WorkflowDefinition workflow, string handler)
    {
        var path = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal) { handler };
        bool grown;
        do
        {
            grown = false;
            foreach (var group in workflow.Connections.GroupBy(c => c.TargetNodeId))
            {
                grown |= !path.Contains(group.Key) && group.All(c => path.Contains(c.SourceNodeId)) && path.Add(group.Key);
            }
        }
        while (grown);

        return path;
    }
}
