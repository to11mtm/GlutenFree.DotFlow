// ────────────────────────────────────────────────────────────────────────────────
// Copyright © GlutenFree 2025. Made with love by Ami-Chan! UwU 💖
// Licensed under the MIT License.
// ────────────────────────────────────────────────────────────────────────────────

using LanguageExt;

namespace Workflow.Core.Models;

/// <summary>
/// Defines a complete workflow with nodes, connections, variables, and configuration. 🌸.
/// </summary>
/// <param name="Id">Unique identifier for this workflow definition. 🆔.</param>
/// <param name="Name">Human-readable name of the workflow. 🏷️.</param>
/// <param name="Description">Optional description explaining what this workflow does. 📝.</param>
/// <param name="Version">Semantic version of this workflow definition. 📊.</param>
/// <param name="Nodes">Immutable array of nodes that make up the workflow. 🧩.</param>
/// <param name="Connections">Immutable array of connections between nodes. 🔗.</param>
/// <param name="Variables">Immutable map of workflow variables (key = variable name). 💾.</param>
/// <param name="Trigger">Optional trigger configuration for how the workflow starts. 🚀.</param>
/// <param name="ErrorHandling">Default error handling behavior for all nodes. 🛡️.</param>
/// <param name="CreatedAt">Timestamp when this workflow was created. 📅.</param>
/// <param name="UpdatedAt">Timestamp when this workflow was last updated. 🔄.</param>
/// <param name="Tags">Immutable array of tags for categorization and search. 🏷️.</param>
/// <remarks>
/// CopilotNote: This is the master definition of a workflow!
/// Uses LanguageExt immutable collections (Arr, HashMap) for structural equality and performance.
/// Think of it as a blueprint - it defines the structure but doesn't contain runtime state.
/// When executed, an instance is created with its own state, nya~! 💖✨.
/// </remarks>
/// <param name="ResumeOnFailover">
/// If the cluster node running it dies, continue on another node instead of failing. The step in flight
/// may run twice, so only set it when the nodes are safe to repeat.
/// </param>
/// <param name="Revision">
/// The saved revision this is (1, 2, 3…), assigned by the store and never by a client. On an update it names the
/// revision the change is based on, and the save is refused if that is no longer the current one. Null: unknown,
/// or the store keeps no revisions.
/// </param>
public record WorkflowDefinition(
    Guid Id,
    string Name,
    string? Description,
    Version Version,
    Arr<NodeDefinition> Nodes,
    Arr<ConnectionDefinition> Connections,
    HashMap<string, VariableDefinition> Variables,
    TriggerDefinition? Trigger = null,
    ErrorHandling? ErrorHandling = null,
    DateTimeOffset? CreatedAt = null,
    DateTimeOffset? UpdatedAt = null,
    Arr<string>? Tags = null,
    bool ResumeOnFailover = false,
    int? Revision = null)
{
    /// <summary>
    /// Returns a string representation of this workflow definition. 📝.
    /// </summary>
    /// <returns>A formatted string with workflow details. ✨.</returns>
    public override string ToString()
    {
        return $"Workflow '{Name}' v{Version} (ID: {Id}, Nodes: {Nodes.Count}, Connections: {Connections.Count})";
    }
}
