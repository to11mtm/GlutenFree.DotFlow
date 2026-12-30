// <copyright file="WaitModule.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Builtin.Flow;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LanguageExt;
using Workflow.Core.Models;
using Workflow.Modules.Abstractions;

/// <summary>
/// <c>builtin.wait</c>: the run goes on here when another system answers, or when a deadline passes.
/// </summary>
/// <remarks>Needs a server that keeps waits: SQLite or Postgres for the run history. Elsewhere the node fails and says so.</remarks>
public sealed partial class WaitModule : IWorkflowModule
{
    /// <summary>The module's id.</summary>
    public const string Id = "builtin.wait";

    /// <summary>The setting with the wait's type.</summary>
    public const string TypeProperty = "type";

    /// <summary>The setting with the deadline.</summary>
    internal const string DeadlineProperty = "deadline";

    /// <summary>The setting that turns the deadline off.</summary>
    internal const string NoDeadlineProperty = "noDeadline";

    /// <inheritdoc/>
    public string ModuleId => Id;

    /// <inheritdoc/>
    public string DisplayName => "Wait for an answer";

    /// <inheritdoc/>
    public string Category => "Flow Control";

    /// <inheritdoc/>
    public string Description => "Stops here until another system answers or a deadline passes, for minutes or for weeks";

    /// <inheritdoc/>
    public string Icon => "⏳";

    /// <inheritdoc/>
    public Version Version => new(1, 0, 0);

    /// <inheritdoc/>
    public ModuleSchema Schema => new(
        Inputs: Arr.create(
            new PortDefinition(
                Name: "input",
                DisplayName: "Input",
                DataType: typeof(object),
                Description: "Optional. Connect a previous step to wait after it",
                IsRequired: false)),
        Outputs: Arr.create(
            new PortDefinition(
                Name: WaitRequest.ReceivedPort,
                DisplayName: "Received",
                DataType: typeof(object),
                Description: "Fires when the answer came. Carries the answer",
                IsRequired: false),
            new PortDefinition(
                Name: WaitRequest.ReceivedAtPort,
                DisplayName: "Received At",
                DataType: typeof(DateTimeOffset),
                Description: "When the answer came",
                IsRequired: false),
            new PortDefinition(
                Name: WaitRequest.AnsweredByPort,
                DisplayName: "Answered By",
                DataType: typeof(object),
                Description: "Who answered: 'way' (address or api), and if known 'caller', 'verified' (whether it signed in) and 'onBehalfOf'",
                IsRequired: false),
            new PortDefinition(
                Name: WaitRequest.TimedOutPort,
                DisplayName: "Timed Out",
                DataType: typeof(DateTimeOffset),
                Description: "Fires when the deadline passed without an answer. Carries the time",
                IsRequired: false)),
        Properties: Arr.create(
            new ModulePropertyDefinition(
                Name: TypeProperty,
                DisplayName: "Type",
                DataType: typeof(string),
                Description: "What kind of answer it needs, such as refund-approval. An administrator says for each type who may answer. Without one, everybody with the address or the role Responder may",
                IsRequired: false,
                DefaultValue: null,
                EditorType: PropertyEditorType.Text),
            new ModulePropertyDefinition(
                Name: DeadlineProperty,
                DisplayName: "Deadline",
                DataType: typeof(string),
                Description: "How long to wait, such as 30m, 12h or 2d 6h, or a time with its time zone, such as 2027-01-31T17:00:00+01:00",
                IsRequired: false,
                DefaultValue: null,
                EditorType: PropertyEditorType.Text,
                SupportsTemplates: true),
            new ModulePropertyDefinition(
                Name: NoDeadlineProperty,
                DisplayName: "No deadline",
                DataType: typeof(bool),
                Description: "Wait for as long as it takes. A run whose answer never comes stays until somebody cancels it",
                IsRequired: false,
                DefaultValue: false,
                EditorType: PropertyEditorType.Boolean)));

    /// <inheritdoc/>
    public ValidationResult ValidateConfiguration(IReadOnlyDictionary<string, object?> configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var errors = new List<ValidationError>();
        if (ReadDeadline(configuration, DateTimeOffset.UtcNow, out _) is { } problem)
        {
            errors.Add(new ValidationError("WAIT_DEADLINE", problem, PropertyName: DeadlineProperty));
        }

        if (TextOf(configuration.GetValueOrDefault(TypeProperty)) is { } type && !WaitTypeId.IsValid(type))
        {
            errors.Add(new ValidationError("WAIT_TYPE", $"'{type}' can't be a type. It needs {WaitTypeId.Rule}.", PropertyName: TypeProperty));
        }

        return errors.Count == 0 ? ValidationResult.Success() : ValidationResult.Failure(errors.ToArray());
    }

    /// <summary>Whether a node waits for an answer: a plain wait or an approval.</summary>
    /// <param name="node">The node.</param>
    /// <returns>Whether it does.</returns>
    public static bool IsWait(NodeDefinition node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return node.ModuleId is Id or ApprovalModule.Id;
    }

    /// <summary>
    /// Reads the type of a wait. It is always read from the workflow itself, so everybody can tell it before the wait begins: the node that
    /// makes its address, the checks before a run, and a server that goes on with a stored run.
    /// </summary>
    /// <param name="node">The waiting node.</param>
    /// <returns>The type; <c>null</c> when it has none, or isn't a wait.</returns>
    public static string? TypeOf(NodeDefinition node)
    {
        return IsWait(node) ? SettingOf(node, TypeProperty) : null;
    }

    /// <summary>Lists the waits of a workflow that have a type.</summary>
    /// <param name="workflow">The workflow.</param>
    /// <returns>The type of each, by the id of its node.</returns>
    public static IReadOnlyDictionary<string, string> TypesIn(WorkflowDefinition workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var node in workflow.Nodes)
        {
            if (TypeOf(node) is { } type)
            {
                types[node.Id] = type;
            }
        }

        return types;
    }

    /// <inheritdoc/>
    public Task<ModuleResult> ExecuteAsync(ModuleExecutionContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Task.FromResult(ReadDeadline(context.Properties, DateTimeOffset.UtcNow, out var deadline) is { } problem
            ? ModuleResult.Fail(problem)
            : ModuleResult.WithWait(new WaitRequest(deadline)));
    }

    /// <summary>Reads a setting of a node that is a name.</summary>
    /// <param name="node">The node.</param>
    /// <param name="property">The setting.</param>
    /// <returns>The name without spaces around it; <c>null</c> when there is none.</returns>
    internal static string? SettingOf(NodeDefinition node, string property)
        => node.Properties.Find(property) is { IsSome: true } setting && (JsonElement)setting is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } value
            ? TextOf(value)
            : null;

    /// <summary>Reads until when to wait.</summary>
    /// <param name="properties">The settings.</param>
    /// <param name="now">The time.</param>
    /// <param name="deadline">The deadline; <c>null</c>: none.</param>
    /// <returns>What is wrong; <c>null</c>: nothing.</returns>
    internal static string? ReadDeadline(IReadOnlyDictionary<string, object?> properties, DateTimeOffset now, out DateTimeOffset? deadline)
    {
        deadline = null;
        var text = (properties.TryGetValue(DeadlineProperty, out var value) ? Convert.ToString(value, CultureInfo.InvariantCulture) : null)?.Trim();
        var none = properties.TryGetValue(NoDeadlineProperty, out var flag)
            && (flag is true || (flag is string s && bool.TryParse(s, out var parsed) && parsed));
        if (string.IsNullOrEmpty(text))
        {
            return none ? null : "Set a deadline, or choose 'No deadline'.";
        }

        if (none)
        {
            return "There is a deadline and 'No deadline' is chosen. Remove one of them.";
        }

        if (DurationPattern().Match(text) is { Success: true } match)
        {
            try
            {
                var duration = TimeSpan.FromDays(Part(match, "d")) + TimeSpan.FromHours(Part(match, "h"))
                    + TimeSpan.FromMinutes(Part(match, "m")) + TimeSpan.FromSeconds(Part(match, "s"));
                deadline = now + duration;
                return null;
            }
            catch (Exception ex) when (ex is OverflowException or ArgumentOutOfRangeException or FormatException)
            {
                return $"The deadline '{text}' is too far away.";
            }
        }

        // With its time zone: the server's own would be a guess.
        if (TimePattern().IsMatch(text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            deadline = time;
            return null;
        }

        return $"'{text}' is not a deadline. Use a duration such as 30m, 12h or 2d 6h, or a time with its time zone such as 2027-01-31T17:00:00+01:00.";
    }

    private static string? TextOf(object? value)
        => Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() is { Length: > 0 } text ? text : null;

    private static double Part(Match match, string unit)
        => match.Groups[unit] is { Success: true } group ? double.Parse(group.Value, CultureInfo.InvariantCulture) : 0;

    [GeneratedRegex(@"^(?=\d)(?:(?<d>\d+(?:\.\d+)?)\s*d)?\s*(?:(?<h>\d+(?:\.\d+)?)\s*h)?\s*(?:(?<m>\d+(?:\.\d+)?)\s*m)?\s*(?:(?<s>\d+(?:\.\d+)?)\s*s)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DurationPattern();

    [GeneratedRegex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d(:\d\d(\.\d+)?)?(Z|[+-]\d\d:\d\d)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TimePattern();
}
