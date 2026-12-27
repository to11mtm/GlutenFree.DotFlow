// <copyright file="TemplateFields.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.UI.Client.Designer.State;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Workflow.UI.Client.Api.Dtos;

/// <summary>
/// Which text of a node's properties the engine fills <c>{{…}}</c> into. Mirrors the server's <c>TemplateText</c>.
/// </summary>
public static class TemplateFields
{
    /// <summary>Whether references in this property are filled in, with the node's settings as they are.</summary>
    /// <param name="property">The property.</param>
    /// <param name="valueOf">Gets another property's value of the same node.</param>
    /// <returns>False when the property doesn't take references or its switch turns them off.</returns>
    public static bool IsExpanded(ModulePropertyDefinitionDto property, Func<string, JsonElement> valueOf)
    {
        ArgumentNullException.ThrowIfNull(property);
        ArgumentNullException.ThrowIfNull(valueOf);
        return property.SupportsTemplates
               && (property.TemplatesOffProperty is not { } off || !JsonValues.AsBool(valueOf(off)));
    }

    /// <summary>Whether references inside objects and lists are filled in too: not in a property declared as text.</summary>
    /// <param name="property">The property.</param>
    /// <returns>True when the property's type allows objects and lists.</returns>
    public static bool ExpandsInside(ModulePropertyDefinitionDto property)
    {
        ArgumentNullException.ThrowIfNull(property);
        return !string.Equals(property.DataType, "System.String", StringComparison.OrdinalIgnoreCase)
               && !string.Equals(property.DataType, "String", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The text in one value that references are filled into (see <see cref="JsonValues.AllText"/>).</summary>
    /// <param name="property">The property.</param>
    /// <param name="value">Its value.</param>
    /// <returns>The text; empty when there is none.</returns>
    public static string TextOf(ModulePropertyDefinitionDto property, JsonElement value)
        => value.ValueKind == JsonValueKind.String || ExpandsInside(property) ? JsonValues.AllText(value) : string.Empty;

    /// <summary>The text of a node that references are filled into, per property.</summary>
    /// <param name="node">The node. Without a schema nothing is known, so there is none.</param>
    /// <returns>The properties that have such text.</returns>
    public static IEnumerable<(string Name, string Text)> Of(DesignerNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        foreach (var (name, value) in node.Properties)
        {
            var property = node.Schema?.Properties?.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (property is null || !IsExpanded(property, other => node.Properties.TryGetValue(other, out var v) ? v : default))
            {
                continue;
            }

            if (TextOf(property, value) is { Length: > 0 } text)
            {
                yield return (name, text);
            }
        }
    }
}
