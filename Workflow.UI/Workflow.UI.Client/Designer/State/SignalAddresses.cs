// <copyright file="SignalAddresses.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.UI.Client.Designer.State;

using System.Collections.Generic;
using System.Linq;

/// <summary>Nodes that make the address for the answer to a wait. They name the wait by its id.</summary>
public static class SignalAddresses
{
    /// <summary>The module that makes an address.</summary>
    public const string ModuleId = "builtin.signal-address";

    /// <summary>Its setting with the waiting node.</summary>
    public const string ForProperty = "for";

    /// <summary>The module that waits.</summary>
    public const string WaitModuleId = "builtin.wait";

    /// <summary>The module that asks for a decision and waits for it. It makes its own address.</summary>
    public const string ApprovalModuleId = "builtin.approval";

    /// <summary>The module whose messages start a workflow. It names one of the server's sources.</summary>
    public const string MessageModuleId = "builtin.message";

    /// <summary>Lists the waits that an address can be for.</summary>
    /// <param name="document">The workflow.</param>
    /// <returns>Their ids, with the name and, where names repeat, the id to show.</returns>
    public static IReadOnlyList<(string Value, string Label)> Waits(DesignerDocument document)
    {
        var waits = document.Nodes.Where(n => n.ModuleId == WaitModuleId).ToList();
        return waits
            .Select(n => (n.Id, string.IsNullOrWhiteSpace(n.Name) || waits.Count(o => o.Name == n.Name) > 1 ? $"{n.Name} ({n.Id})".Trim() : n.Name))
            .ToList();
    }

    /// <summary>Lets a copied address answer the copied wait, if that was copied too.</summary>
    /// <param name="node">The copy.</param>
    /// <param name="newIds">The new id of each copied node.</param>
    public static void Follow(DesignerNode node, IReadOnlyDictionary<string, string> newIds)
    {
        if (node.ModuleId == ModuleId
            && node.Properties.TryGetValue(ForProperty, out var wait)
            && newIds.TryGetValue(JsonValues.ToText(wait), out var copy))
        {
            node.Properties[ForProperty] = JsonValues.FromString(copy);
        }
    }
}
