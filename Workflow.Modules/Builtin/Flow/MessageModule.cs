// <copyright file="MessageModule.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Builtin.Flow;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LanguageExt;
using Workflow.Core.Models;
using Workflow.Modules.Abstractions;

/// <summary>
/// <c>builtin.message</c>: a message of a source starts the workflow here (docs/architecture/plans/15a-approvals-and-triggers.md, T3).
/// </summary>
/// <remarks>The server reads the settings of this step to find the workflows that a message starts. The step only hands the message on.</remarks>
public sealed class MessageModule : IWorkflowModule
{
    private const string SampleProperty = "sample";

    /// <inheritdoc/>
    public string ModuleId => MessageTrigger.ModuleId;

    /// <inheritdoc/>
    public string DisplayName => "Message";

    /// <inheritdoc/>
    public string Category => "Triggers";

    /// <inheritdoc/>
    public string Description => "A message starts the workflow here, such as a signed webhook. One message starts it once";

    /// <inheritdoc/>
    public string Icon => "📨";

    /// <inheritdoc/>
    public Version Version => new(1, 0, 0);

    /// <inheritdoc/>
    public ModuleSchema Schema => new(
        Inputs: Arr<PortDefinition>.Empty,
        Outputs: Arr.create(
            new PortDefinition("body", "Body", typeof(object), "What was sent: the JSON, or a text", false),
            new PortDefinition("id", "Id", typeof(string), "The sender's id of the message, if it has one", false),
            new PortDefinition("headers", "Headers", typeof(Dictionary<string, object?>), "The headers, with names in lower case. Without signatures and keys", false),
            new PortDefinition("query", "Query", typeof(Dictionary<string, object?>), "What came after the question mark of the address", false),
            new PortDefinition("receivedAt", "Received At", typeof(DateTimeOffset), "When it came", false)),
        Properties: Arr.create(
            new ModulePropertyDefinition(
                Name: MessageTrigger.SourceProperty,
                DisplayName: "Source",
                DataType: typeof(string),
                Description: "Where the messages come from. An administrator sets sources up under Settings → Message sources",
                IsRequired: true),
            new ModulePropertyDefinition(
                Name: MessageTrigger.OnlyIfProperty,
                DisplayName: "Only if",
                DataType: typeof(string),
                Description: "Optional. Which messages start this workflow, as an expression over body, headers and query, such as: body.event === 'created'",
                IsRequired: false),
            new ModulePropertyDefinition(
                Name: SampleProperty,
                DisplayName: "Sample body",
                DataType: typeof(object),
                Description: "Optional. Used as the body when somebody starts the workflow by hand, to try it",
                IsRequired: false,
                EditorType: PropertyEditorType.Json)));

    /// <inheritdoc/>
    public ValidationResult ValidateConfiguration(IReadOnlyDictionary<string, object?> configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var source = Convert.ToString(configuration.GetValueOrDefault(MessageTrigger.SourceProperty), CultureInfo.InvariantCulture)?.Trim();
        return string.IsNullOrEmpty(source)
            ? ValidationResult.Failure(new ValidationError("MESSAGE_SOURCE", "Choose the source of the messages.", PropertyName: MessageTrigger.SourceProperty))
            : ValidationResult.Success();
    }

    /// <inheritdoc/>
    public Task<ModuleResult> ExecuteAsync(ModuleExecutionContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var message = context.Inputs.GetValueOrDefault(MessageTrigger.InputKey) as IDictionary<string, object?>;
        object? Of(string name) => message is not null && message.TryGetValue(name, out var value) ? value : null;
        return Task.FromResult(ModuleResult.Ok(new Dictionary<string, object?>
        {
            ["body"] = message is null ? context.Properties.GetValueOrDefault(SampleProperty) : Of("body"),
            ["id"] = Of("id"),
            ["headers"] = Of("headers") ?? new Dictionary<string, object?>(),
            ["query"] = Of("query") ?? new Dictionary<string, object?>(),
            ["receivedAt"] = Of("receivedAt"),
        }));
    }
}
