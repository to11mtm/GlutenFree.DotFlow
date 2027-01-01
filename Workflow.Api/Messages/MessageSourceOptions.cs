// <copyright file="MessageSourceOptions.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Messages;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Workflow.Core.Models;
using Workflow.Messaging;

/// <summary>
/// The message sources and connections that the server's settings define (sections <c>Messages:Sources</c> and <c>Messages:Connections</c>, by
/// name). The UI can't change them.
/// </summary>
public sealed class MessageSourceOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Messages";

    // So that a password can come from a mounted file.
    private const string FileSuffix = "File";

    /// <summary>Gets the sources.</summary>
    public Dictionary<string, MessageSourceRules> Sources { get; } = new(StringComparer.Ordinal);

    /// <summary>Gets the connections.</summary>
    public Dictionary<string, MessageConnectionRules> Connections { get; } = new(StringComparer.Ordinal);

    /// <summary>Reads and checks the settings. One that is wrong stops the server: it would be noticed too late otherwise.</summary>
    /// <param name="configuration">The server's settings.</param>
    /// <param name="kinds">The kinds that there are.</param>
    /// <returns>The sources and connections.</returns>
    /// <exception cref="InvalidOperationException">One of them can't work.</exception>
    public static MessageSourceOptions Read(IConfiguration configuration, MessageKinds kinds)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(kinds);
        var result = new MessageSourceOptions();
        foreach (var section in configuration.GetSection(SectionName + ":Connections").GetChildren())
        {
            var rules = new MessageConnectionRules();
            section.Bind(rules);
            if (kinds.Connection(rules.Kind ?? string.Empty) is { } kind)
            {
                rules.Settings = SettingsOf(section, kind.Fields, nameof(MessageConnectionRules.Kind), nameof(MessageConnectionRules.Workflows));
            }

            ThrowIf(section, MessageConnectionService.Read(section.Key, rules, kinds, null).Problems);
            result.Connections[section.Key] = rules;
        }

        foreach (var section in configuration.GetSection(SectionName + ":Sources").GetChildren())
        {
            var rules = new MessageSourceRules();
            section.Bind(rules);
            if (kinds.Source(rules.Kind) is { } kind)
            {
                rules.Settings = SettingsOf(
                    section, MessageKinds.FieldsOf(kind), nameof(MessageSourceRules.Kind), nameof(MessageSourceRules.Enabled), nameof(MessageSourceRules.Workflows));
            }

            ThrowIf(section, MessageSourceService.Read(section.Key, rules, kinds, null).Problems);
            result.Sources[section.Key] = rules;
        }

        return result;
    }

    private static void ThrowIf(IConfigurationSection section, IReadOnlyList<string> problems)
    {
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"{section.Path}: {string.Join(" ", problems)}");
        }
    }

    private static Dictionary<string, JsonElement> SettingsOf(IConfigurationSection section, IReadOnlyList<KindField> fields, params string[] others)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in section.GetChildren().Where(c => !others.Contains(c.Key, StringComparer.OrdinalIgnoreCase)))
        {
            if (fields.Any(f => string.Equals(f.Name, child.Key, StringComparison.OrdinalIgnoreCase)))
            {
                result[child.Key] = JsonSerializer.SerializeToElement(child.Value);
            }
            else if (fields.FirstOrDefault(f => f.Secret && string.Equals(f.Name + FileSuffix, child.Key, StringComparison.OrdinalIgnoreCase)) is { } secret && child.Value is { Length: > 0 } path)
            {
                result[secret.Name] = JsonSerializer.SerializeToElement(ReadFile(child.Path, path));
            }
            else
            {
                // A typing error must not pass for the default.
                throw new InvalidOperationException($"{child.Path}: there is no such setting. There are: {string.Join(", ", fields.Select(f => f.Name).Concat(others))}.");
            }
        }

        return result;
    }

    private static string ReadFile(string setting, string path)
    {
        try
        {
            return File.ReadAllText(path).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"{setting}: the file can't be read. {ex.Message}", ex);
        }
    }
}

/// <summary>A source, in the server's settings and in the API.</summary>
public sealed class MessageSourceRules
{
    /// <summary>The longest expression.</summary>
    public const int MaxExpression = 1000;

    /// <summary>The most workflows that a source or a connection can name.</summary>
    public const int MostWorkflows = 200;

    /// <summary>Gets or sets what it is.</summary>
    public string Kind { get; set; } = WebhookSignatures.Kind;

    /// <summary>Gets or sets a value indicating whether its messages are taken.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets the workflows that it may start; none: all.</summary>
    public List<Guid>? Workflows { get; set; }

    /// <summary>Gets or sets the settings that its kind has, such as <c>signature</c> or <c>subject</c>. They stand beside the others.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Settings { get; set; }

    /// <summary>Says what is wrong with what every source has.</summary>
    /// <param name="id">Its name.</param>
    /// <returns>One sentence for each problem.</returns>
    public IEnumerable<string> ProblemsOf(string id)
    {
        if (!WaitTypeId.IsValid(id))
        {
            yield return $"The name needs {WaitTypeId.Rule}.";
        }

        if (this.Workflows is { Count: > MostWorkflows })
        {
            yield return $"A source can name {MostWorkflows} workflows.";
        }
    }
}

/// <summary>A connection, in the server's settings and in the API.</summary>
public sealed class MessageConnectionRules
{
    /// <summary>Gets or sets what it is, such as <c>nats</c>.</summary>
    public string? Kind { get; set; }

    /// <summary>Gets or sets the workflows that may ask through it; none: all.</summary>
    public List<Guid>? Workflows { get; set; }

    /// <summary>Gets or sets the settings that its kind has. They stand beside the kind.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Settings { get; set; }
}
