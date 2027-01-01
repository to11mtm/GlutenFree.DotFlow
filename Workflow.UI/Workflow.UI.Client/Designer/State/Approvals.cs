// <copyright file="Approvals.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.UI.Client.Designer.State;

using System;
using System.Collections.Generic;
using System.Text.Json;
using Workflow.UI.Client.Api.Dtos;

/// <summary>What the designer knows about the approval step.</summary>
public static class Approvals
{
    private const string AskByProperty = "askBy";

    /// <summary>Whether a setting matters for a node. An approval has some that are only for one way of asking.</summary>
    /// <param name="moduleId">The node's module.</param>
    /// <param name="property">The setting.</param>
    /// <param name="settings">The node's settings now.</param>
    /// <returns>Whether to show it.</returns>
    public static bool Shows(string moduleId, string property, IReadOnlyDictionary<string, JsonElement> settings)
    {
        if (moduleId != SignalAddresses.ApprovalModuleId)
        {
            return true;
        }

        var askBy = settings.TryGetValue(AskByProperty, out var value) ? JsonValues.ToText(value) : string.Empty;
        return property switch
        {
            "url" or "bearerToken" => askBy is "http" or "task",
            "headers" => askBy == "http",
            "remindAfter" => askBy is not ("" or "none" or "task"),

            // Every other way goes through a connection.
            "connection" or "sendTo" => askBy is not ("" or "none" or "http" or "task"),
            "taskType" or "askedBy" => askBy == "task",
            _ => true,
        };
    }

    /// <summary>Says how a run's last approval ended, for lists.</summary>
    /// <param name="decision">The decision as the API gives it.</param>
    /// <returns>A few words; <c>null</c>: there was no approval.</returns>
    public static string? Describe(string? decision) => decision switch
    {
        null or "" => null,
        "timedOut" => "nobody answered",
        _ => decision,
    };

    /// <summary>
    /// Makes a workflow with an approval to start from: prepare, ask, and one way on for each outcome. The type is left open, because only
    /// an administrator can say who may answer.
    /// </summary>
    /// <returns>The workflow, not saved.</returns>
    public static WorkflowDto Template()
    {
        static NodeDto Node(string id, string module, string name, double x, double y, object settings)
            => new(id, module, name, JsonSerializer.SerializeToElement(settings).Deserialize<Dictionary<string, JsonElement>>()!, new PositionDto(x, y));
        static ConnectionDto Edge(string source, string port, string target) => new(source, port, target, "input");

        return new WorkflowDto(
            Guid.Empty,
            "With an approval",
            "Asks for a decision, waits for as long as it takes, and goes on with the answer.",
            "1.0.0",
            new List<NodeDto>
            {
                Node("prepare", "builtin.script", "Prepare", 100, 260, new { language = "javascript", code = "// What the decision is about. Replace this.\nreturn { amount: 120, customer: 'A. Miller' };" }),
                Node("approval", SignalAddresses.ApprovalModuleId, "Ask for approval", 460, 260, new
                {
                    question = "Refund {{prepare.result.amount}} € to {{prepare.result.customer}}?",
                    values = "{{prepare.result}}",
                    askBy = "none",
                    deadline = "3d",
                }),
                Node("approved", "builtin.log", "Approved", 840, 100, new { message = "Approved: do it here.", level = "Information" }),
                Node("rejected", "builtin.log", "Rejected", 840, 260, new { message = "Rejected.", level = "Information" }),
                Node("timedOut", "builtin.log", "Nobody answered", 840, 420, new { message = "Nobody answered in time.", level = "Warning" }),
            },
            new List<ConnectionDto>
            {
                Edge("prepare", "result", "approval"),
                Edge("approval", "approved", "approved"),
                Edge("approval", "rejected", "rejected"),
                Edge("approval", "timedOut", "timedOut"),
            },
            null,
            null,
            null,
            null,
            null,
            null);
    }
}
