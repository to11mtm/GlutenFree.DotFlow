// <copyright file="LiteralBraceChecker.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Validation;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Workflow.Core.Models;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Binding;

/// <summary>
/// Warns on save about <c>{{…}}</c> that looks like another template language, such as Mustache, or names a node
/// that doesn't exist. It can't be filled in, so the node will fail.
/// </summary>
/// <remarks>
/// Only what is certain from the workflow alone. An unknown <c>{{Variable.x}}</c> isn't reported: it can be a global
/// variable or a run input. Expressions aren't evaluated here; in them, only a name such as <c>request-1.body</c> is
/// certain to mean a node.
/// </remarks>
public static class LiteralBraceChecker
{
    /// <summary>The warning code.</summary>
    public const string Code = "VB003";

    private static readonly Regex TokenPattern = new(@"(?<!\\)\{\{\s*(.+?)\s*\}\}", RegexOptions.Compiled);

    private static readonly Regex NodeReference = new(@"^([A-Za-z_][A-Za-z0-9_\-]*)\.[A-Za-z0-9_]+(\.[A-Za-z0-9_]+)*$", RegexOptions.Compiled);

    private static readonly Regex SingleName = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    /// <summary>A Mustache section, its end, a partial, or an unescaped value. A regular expression has a second slash.</summary>
    private static readonly Regex TemplateTag = new(@"^([#^>&]|/[^/]*$)", RegexOptions.Compiled);

    private static readonly HashSet<string> ReservedRoots = new(StringComparer.OrdinalIgnoreCase) { "Variable", "input", "item" };

    private static readonly HashSet<string> KnownNames = new(StringComparer.Ordinal) { "true", "false", "null", "undefined", "NaN", "Infinity" };

    /// <summary>Finds the braces in one node that can't be filled in.</summary>
    /// <param name="workflow">The workflow.</param>
    /// <param name="node">The node.</param>
    /// <param name="module">The module the node runs (for which properties take references).</param>
    /// <returns>At most one warning per property.</returns>
    public static IEnumerable<ValidationWarning> Check(WorkflowDefinition workflow, NodeDefinition node, IWorkflowModule module)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(module);

        foreach (var (propertyName, text) in TemplateText.Of(node, module.Schema.Properties))
        {
            var found = TokenPattern.Matches(text)
                .Where(t => !CanResolve(workflow, t.Groups[1].Value))
                .Select(t => t.Value)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (found.Count == 0)
            {
                continue;
            }

            var off = module.Schema.Properties
                .FirstOrDefault(p => string.Equals(p.Name, propertyName, StringComparison.OrdinalIgnoreCase))?.TemplatesOffProperty;
            yield return new ValidationWarning(
                Code,
                $"'{propertyName}': {string.Join(", ", found.Take(3))}{(found.Count > 3 ? ", …" : string.Empty)} can't be filled in, so this "
                + @"node will fail at run time. If the braces are meant literally, write \{\{ instead of {{"
                + (off is null ? "." : $", or turn on '{off}'."),
                node.Id);
        }
    }

    private static bool CanResolve(WorkflowDefinition workflow, string expression)
    {
        if (TemplateTag.IsMatch(expression))
        {
            return false;
        }

        if (SingleName.IsMatch(expression))
        {
            return KnownNames.Contains(expression)
                   || string.Equals(expression, "input", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(expression, "item", StringComparison.OrdinalIgnoreCase);
        }

        var reference = NodeReference.Match(expression);
        return reference.Success
            ? ReservedRoots.Contains(reference.Groups[1].Value) || IsNode(reference.Groups[1].Value)
            : ReferenceTokens.In(expression).All(t => !t.MustBeName || t.HyphenatedNode(IsNode) is not null);

        bool IsNode(string id) => workflow.Nodes.Any(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase));
    }
}
