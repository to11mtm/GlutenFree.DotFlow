// <copyright file="KindField.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Messaging;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>A value that a field can have.</summary>
/// <param name="Value">The value.</param>
/// <param name="Label">What people see.</param>
public sealed record FieldChoice(string Value, string Label);

/// <summary>A setting that a kind of source or connection has. The pages are made from these, so a new kind needs no page of its own.</summary>
/// <param name="Name">Its name in the settings and the API, such as <c>subject</c>.</param>
/// <param name="Label">What people see.</param>
public sealed record KindField(string Name, string Label)
{
    /// <summary>Gets more about it, for people.</summary>
    public string? Help { get; init; }

    /// <summary>Gets an example.</summary>
    public string? Example { get; init; }

    /// <summary>Gets a value indicating whether it has to be set.</summary>
    public bool Required { get; init; }

    /// <summary>Gets a value indicating whether it is never shown again. Left empty when something is changed, the one from before stays.</summary>
    public bool Secret { get; init; }

    /// <summary>
    /// Gets a value indicating whether it says where the secrets are sent. If it changes, they have to be entered again. Otherwise somebody could
    /// have them sent to a place of their own, and read them there.
    /// </summary>
    public bool Destination { get; init; }

    /// <summary>Gets a value indicating whether it has several lines.</summary>
    public bool Multiline { get; init; }

    /// <summary>Gets the values that it can have; none: any. The first one counts when it isn't set.</summary>
    public IReadOnlyList<FieldChoice> Choices { get; init; } = Array.Empty<FieldChoice>();

    /// <summary>Gets the other setting that it depends on, and the value that this needs; <c>null</c>: it always counts.</summary>
    public FieldCondition? If { get; init; }

    /// <summary>Whether the field counts, with these settings.</summary>
    /// <param name="settings">The settings.</param>
    /// <param name="fields">All fields of the kind.</param>
    /// <returns>Whether it does.</returns>
    public bool Counts(KindSettings settings, IReadOnlyList<KindField> fields)
        => this.If is not { } condition
            || (settings[condition.Field] ?? fields.FirstOrDefault(f => f.Name == condition.Field)?.Choices.FirstOrDefault()?.Value) == condition.Value;
}

/// <summary>When a setting counts.</summary>
/// <param name="Field">The other setting.</param>
/// <param name="Value">The value that it has then.</param>
public sealed record FieldCondition(string Field, string Value);
