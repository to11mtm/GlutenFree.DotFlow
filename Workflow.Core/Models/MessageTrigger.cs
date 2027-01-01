// <copyright file="MessageTrigger.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Core.Models;

using System;
using System.Linq;
using System.Text.Json;

/// <summary>Finds the message source that starts a workflow: the one of its <c>builtin.message</c> step.</summary>
public static class MessageTrigger
{
    /// <summary>The module that receives a message.</summary>
    public const string ModuleId = "builtin.message";

    /// <summary>Its setting with the source.</summary>
    public const string SourceProperty = "source";

    /// <summary>Its setting with the condition.</summary>
    public const string OnlyIfProperty = "onlyIf";

    /// <summary>The input of a run with the message that started it.</summary>
    public const string InputKey = "__message__";

    /// <summary>Finds the step that receives messages.</summary>
    /// <param name="workflow">The workflow.</param>
    /// <returns>The step; <c>null</c> when it has none. With several, the first: the validator refuses that.</returns>
    public static NodeDefinition? StepOf(WorkflowDefinition workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        return workflow.Nodes.FirstOrDefault(n => n.ModuleId == ModuleId);
    }

    /// <summary>Reads which source starts a workflow.</summary>
    /// <param name="workflow">The workflow.</param>
    /// <returns>Its name; <c>null</c> when no message starts it.</returns>
    public static string? SourceOf(WorkflowDefinition workflow) => StepOf(workflow) is { } step ? SettingOf(step, SourceProperty) : null;

    /// <summary>Reads a setting of the step that is a text.</summary>
    /// <param name="step">The step.</param>
    /// <param name="property">The setting.</param>
    /// <returns>The text without spaces around it; <c>null</c> when there is none.</returns>
    public static string? SettingOf(NodeDefinition step, string property)
        => step.Properties.Find(property) is { IsSome: true } setting
            && (JsonElement)setting is { ValueKind: JsonValueKind.String } value
            && value.GetString()!.Trim() is { Length: > 0 } text
            ? text
            : null;
}
