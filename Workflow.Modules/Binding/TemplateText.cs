// <copyright file="TemplateText.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Binding;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using LanguageExt;
using Workflow.Core.Models;

/// <summary>
/// Which text of a node's properties the binder fills <c>{{…}}</c> into. The binder and the checks on save
/// share it, so they can't disagree. The designer's counterpart is <c>TemplateFields</c>.
/// </summary>
internal static class TemplateText
{
    /// <summary>Whether references in this property are filled in, with the node's settings as they are.</summary>
    /// <param name="property">The property.</param>
    /// <param name="valueOf">Gets another property's value of the same node; null when it isn't set.</param>
    /// <returns>False when the property doesn't take references or its switch turns them off.</returns>
    public static bool IsExpanded(ModulePropertyDefinition property, Func<string, object?> valueOf)
        => property.SupportsTemplates
           && (property.TemplatesOffProperty is not { } off || !IsTrue(valueOf(off)));

    /// <summary>
    /// Whether references inside objects and lists are filled in too. A property that is declared as text takes
    /// them only when its value is text.
    /// </summary>
    /// <param name="property">The property.</param>
    /// <returns>True when the property's type allows objects and lists.</returns>
    public static bool ExpandsInside(ModulePropertyDefinition property) => property.DataType != typeof(string);

    /// <summary>
    /// The text of a node that references are filled into, per property. The texts inside an object or list are
    /// joined with line breaks, which a reference can't span.
    /// </summary>
    /// <param name="node">The node.</param>
    /// <param name="schema">The module's properties.</param>
    /// <returns>The properties that have such text.</returns>
    public static IEnumerable<(string PropertyName, string Text)> Of(NodeDefinition node, Arr<ModulePropertyDefinition> schema)
    {
        object? ValueOf(string name)
            => node.Properties
                .Where(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase))
                .Select(p => (object?)p.Value)
                .FirstOrDefault();

        foreach (var (name, value) in node.Properties)
        {
            var property = schema.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (property is null
                || !IsExpanded(property, ValueOf)
                || (value.ValueKind != JsonValueKind.String && !ExpandsInside(property)))
            {
                continue;
            }

            var text = string.Join('\n', Strings(value));
            if (text.Length > 0)
            {
                yield return (name, text);
            }
        }
    }

    private static IEnumerable<string> Strings(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => [value.GetString() ?? string.Empty],
        JsonValueKind.Object => value.EnumerateObject().SelectMany(p => Strings(p.Value)),
        JsonValueKind.Array => value.EnumerateArray().SelectMany(Strings),
        _ => [],
    };

    private static bool IsTrue(object? value) => value switch
    {
        bool on => on,
        string text => bool.TryParse(text, out var on) && on,
        JsonElement { ValueKind: JsonValueKind.True } => true,
        JsonElement { ValueKind: JsonValueKind.String } json => IsTrue(json.GetString()),
        _ => false,
    };
}
