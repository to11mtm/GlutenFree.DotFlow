// <copyright file="MessageKinds.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Messages;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Workflow.Messaging;

/// <summary>The kinds of sources, connections and ways to ask that this server has. Each broker's project adds its own.</summary>
public sealed class MessageKinds
{
    private const int LongestValue = 1000;
    private const int LongestText = 20_000;

    /// <summary>Initializes a new instance of the <see cref="MessageKinds"/> class.</summary>
    /// <param name="sources">The kinds of sources.</param>
    /// <param name="connections">The kinds of connections.</param>
    /// <param name="senders">The ways to ask through a connection.</param>
    public MessageKinds(IEnumerable<IMessageSourceKind> sources, IEnumerable<IConnectionKind> connections, IEnumerable<IMessageSender> senders)
    {
        this.Sources = sources.ToList();
        this.Connections = connections.ToList();
        this.Senders = senders.ToList();
    }

    /// <summary>Gets the kinds of sources.</summary>
    public IReadOnlyList<IMessageSourceKind> Sources { get; }

    /// <summary>Gets the kinds of connections.</summary>
    public IReadOnlyList<IConnectionKind> Connections { get; }

    /// <summary>Gets the ways to ask through a connection.</summary>
    public IReadOnlyList<IMessageSender> Senders { get; }

    /// <summary>Gets the settings that a source has: those of its kind, and those that the host knows.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>The fields.</returns>
    public static IReadOnlyList<KindField> FieldsOf(IMessageSourceKind kind)
    {
        ArgumentNullException.ThrowIfNull(kind);
        var fields = new List<KindField>();
        if (kind is IReceivedSourceKind { ConnectionKind: not null })
        {
            fields.Add(new KindField(MessageFields.Connection, "Connection") { Required = true, Help = "An administrator adds connections under Settings → Message connections." });
        }

        fields.AddRange(kind.Fields);
        fields.Add(new KindField(MessageFields.IdFrom, "Where the message's id is (optional)")
        {
            Help = "An expression. A message with the same id is taken only once."
                + (kind is IReceivedSourceKind ? " Empty: the id that the broker knows it by." : " One without an id starts a workflow each time it comes."),
        });
        return fields;
    }

    /// <summary>Finds a kind of source.</summary>
    /// <param name="kind">Its name.</param>
    /// <returns>The kind; <c>null</c>: this server doesn't have it.</returns>
    public IMessageSourceKind? Source(string kind) => this.Sources.FirstOrDefault(k => k.Kind == kind);

    /// <summary>Finds a kind of connection.</summary>
    /// <param name="kind">Its name.</param>
    /// <returns>The kind; <c>null</c>: this server doesn't have it.</returns>
    public IConnectionKind? Connection(string kind) => this.Connections.FirstOrDefault(k => k.Kind == kind);

    /// <summary>Makes the settings of a source or connection from what was entered, and checks them.</summary>
    /// <param name="kind">Its kind.</param>
    /// <param name="fields">The settings that it can have.</param>
    /// <param name="entered">What was entered. Other names are ignored.</param>
    /// <param name="before">What it had before, with the same kind. Secrets that weren't entered stay.</param>
    /// <returns>The settings, and one sentence for each problem.</returns>
    public static (KindSettings Settings, IReadOnlyList<string> Problems) Read(
        ISettingsKind kind, IReadOnlyList<KindField> fields, IReadOnlyDictionary<string, JsonElement>? entered, KindSettings? before)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(fields);
        var all = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in entered ?? new Dictionary<string, JsonElement>())
        {
            all[name] = value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        }

        var problems = new List<string>();
        var moved = before is not null && fields.Any(f => f.Destination && before[f.Name] != all.GetValueOrDefault(f.Name)?.Trim());
        var asked = new KindSettings(all);
        var result = new Dictionary<string, string?>();
        foreach (var field in fields.Where(f => f.Counts(asked, fields)))
        {
            var value = asked[field.Name];
            if (field.Secret && value is null && before?[field.Name] is { } kept)
            {
                if (moved)
                {
                    problems.Add($"It goes to another address now, so enter this again: {field.Label}.");
                    continue;
                }

                value = kept;
            }

            value = field.Secret ? value : value?.Trim();
            result[field.Name] = value;
            if (value is null)
            {
                if (field.Required)
                {
                    problems.Add($"This is missing: {field.Label}.");
                }
            }
            else if (value.Length > (field.Multiline ? LongestText : LongestValue))
            {
                problems.Add($"{field.Label}: at most {(field.Multiline ? LongestText : LongestValue)} characters.");
            }
            else if (field.Choices.Count > 0 && field.Choices.All(c => c.Value != value))
            {
                problems.Add($"{field.Label}: '{value}' isn't possible. Choose {string.Join(", ", field.Choices.Select(c => c.Value))}.");
            }
        }

        var settings = new KindSettings(result);
        if (problems.Count == 0)
        {
            problems.AddRange(kind.ProblemsOf(settings));
        }

        return (settings, problems);
    }

    /// <summary>Gets the settings that may be shown.</summary>
    /// <param name="fields">The settings that it can have.</param>
    /// <param name="settings">What it has.</param>
    /// <returns>Those that are no secrets.</returns>
    public static Dictionary<string, JsonElement> Visible(IReadOnlyList<KindField> fields, KindSettings? settings)
        => fields.Where(f => !f.Secret && settings?[f.Name] is not null).ToDictionary(f => f.Name, f => JsonSerializer.SerializeToElement(settings![f.Name]), StringComparer.Ordinal);
}
