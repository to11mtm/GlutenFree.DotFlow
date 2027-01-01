// <copyright file="KindSettings.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Messaging;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

/// <summary>The settings of a source or a connection, by name. Which ones there are is up to its kind. Upper and lower case of the names don't matter.</summary>
public sealed class KindSettings
{
    private readonly Dictionary<string, string> values;

    /// <summary>Initializes a new instance of the <see cref="KindSettings"/> class.</summary>
    /// <param name="values">The settings. Empty ones are left out.</param>
    public KindSettings(IEnumerable<KeyValuePair<string, string?>> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        this.values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                this.values[name] = value.Trim();
            }
        }
    }

    /// <summary>Gets a setting; <c>null</c> when it isn't set.</summary>
    /// <param name="name">Its name.</param>
    public string? this[string name] => this.values.GetValueOrDefault(name);

    /// <summary>Reads settings that were stored.</summary>
    /// <param name="json">What <see cref="ToJson"/> made.</param>
    /// <returns>The settings.</returns>
    /// <exception cref="JsonException">They aren't settings.</exception>
    public static KindSettings FromJson(byte[] json) => new(JsonSerializer.Deserialize<Dictionary<string, string?>>(json) ?? throw new JsonException("There are no settings."));

    /// <summary>Gets the settings as they are stored. Encrypt them: some are secrets.</summary>
    /// <returns>The bytes.</returns>
    public byte[] ToJson() => JsonSerializer.SerializeToUtf8Bytes(this.values);

    /// <summary>Whether the other settings are the same.</summary>
    /// <param name="other">The other ones.</param>
    /// <returns>Whether they are.</returns>
    public bool IsSameAs(KindSettings? other)
        => other is not null && this.values.Count == other.values.Count && this.values.All(v => other[v.Key] == v.Value);
}
