// ────────────────────────────────────────────────────────────────────────────────
// Copyright © GlutenFree 2025. Made with love by Ami-Chan! UwU 💖
// Licensed under the MIT License.
// ────────────────────────────────────────────────────────────────────────────────

namespace Workflow.Core.Models;

using System;
using LanguageExt;

/// <summary>
/// Defines the schema for a workflow module (its inputs, outputs, and configuration). 📐.
/// </summary>
/// <param name="Inputs">Immutable array of input port definitions. 📥.</param>
/// <param name="Outputs">Immutable array of output port definitions. 📤.</param>
/// <param name="Properties">Immutable array of configuration property definitions. ⚙️.</param>
/// <remarks>
/// <para>
/// CopilotNote: This is the "contract" that defines what a module can do!
/// Modules expose this schema so the workflow designer knows what ports and properties to show.
/// Uses LanguageExt Arr for structural equality! Super smart! 💖.
/// </para>
/// </remarks>
public record ModuleSchema(
    Arr<PortDefinition> Inputs,
    Arr<PortDefinition> Outputs,
    Arr<ModulePropertyDefinition> Properties)
{
    /// <summary>
    /// Creates an empty schema with no inputs, outputs, or properties.
    /// </summary>
    public static ModuleSchema Empty => new(
        Arr<PortDefinition>.Empty,
        Arr<PortDefinition>.Empty,
        Arr<ModulePropertyDefinition>.Empty);
}

/// <summary>
/// 🔌 Defines an input or output port for a module.
/// Ports are the connection points for data flow between nodes.
/// </summary>
/// <param name="Name">The unique name of the port (used in connections). 🏷️.</param>
/// <param name="DisplayName">The display name shown in UI. 🎨.</param>
/// <param name="DataType">The .NET type of data this port handles. 📊.</param>
/// <param name="Description">A human-readable description of what this port does. 📝.</param>
/// <param name="IsRequired">Whether this port must be connected. Default is true for inputs. ✅.</param>
/// <param name="DefaultValue">The default value if not connected (for optional inputs). 💫.</param>
/// <param name="SupportsTemplates">
/// Whether <c>{{…}}</c> references are resolved in this port's value. Defaults to <b>false</b>:
/// an input's value is data produced by an upstream node or supplied as a run input, never text an
/// author typed, so expanding it would let untrusted data reference workflow variables. 🛡️.
/// </param>
/// <param name="IsStreaming">
/// Whether this port carries a <c>StreamItem</c> stream rather than a single value (Phase 5.1). 🌊
/// Streaming outputs may only connect to streaming inputs and vice versa; the
/// <c>builtin.stream.collect</c> / <c>builtin.stream.fromitems</c> bridges convert between the two
/// worlds. Defaults to <b>false</b> so every existing module stays batch~ ✨.
/// </param>
/// <remarks>
/// <para>
/// CopilotNote: Ports are different from properties! Ports carry data between nodes,
/// while properties are configuration settings for the node itself. Think of ports
/// as the plugs on the side of the node, and properties as the knobs on top~ 💖.
/// </para>
/// </remarks>
public record PortDefinition(
    string Name,
    string DisplayName,
    Type DataType,
    string? Description = null,
    bool IsRequired = true,
    object? DefaultValue = null,
    bool SupportsTemplates = false,
    bool IsStreaming = false)
{
    /// <summary>
    /// Creates a port definition with name as display name.
    /// </summary>
    /// <param name="name">The port name (also used as display name).</param>
    /// <param name="dataType">The data type.</param>
    /// <param name="isRequired">Whether the port is required.</param>
    /// <param name="supportsTemplates">Whether <c>{{…}}</c> references are resolved in this port's value.</param>
    /// <returns>A new PortDefinition.</returns>
    public static PortDefinition Create(string name, Type dataType, bool isRequired = true, bool supportsTemplates = false)
        => new(name, name, dataType, null, isRequired, null, supportsTemplates);

    /// <summary>
    /// Creates a port definition for a generic type.
    /// </summary>
    /// <typeparam name="T">The data type.</typeparam>
    /// <param name="name">The port name.</param>
    /// <param name="isRequired">Whether the port is required.</param>
    /// <param name="supportsTemplates">Whether <c>{{…}}</c> references are resolved in this port's value.</param>
    /// <returns>A new PortDefinition.</returns>
    public static PortDefinition Create<T>(string name, bool isRequired = true, bool supportsTemplates = false)
        => new(name, name, typeof(T), null, isRequired, null, supportsTemplates);

    /// <summary>
    /// Creates a <b>streaming</b> port definition carrying <c>StreamItem</c>s (Phase 5.1). 🌊.
    /// </summary>
    /// <param name="name">The port name (also used as display name).</param>
    /// <param name="isRequired">Whether the port must be connected.</param>
    /// <param name="description">Optional human-readable description.</param>
    /// <returns>A new streaming PortDefinition.</returns>
    /// <remarks>
    /// CopilotNote: Streaming ports always carry <c>StreamItem</c>, so the data type is fixed —
    /// the shape rule (stream↔stream only) is what the designer and validator enforce~ ✨.
    /// </remarks>
    public static PortDefinition CreateStreaming(string name, bool isRequired = true, string? description = null)
        => new(name, name, typeof(StreamItem), description, isRequired, null, false, true);
}

/// <summary>
/// ⚙️ Defines a configurable property for a module.
/// Properties are settings that configure how the module behaves.
/// </summary>
/// <param name="Name">The unique name of the property. 🏷️.</param>
/// <param name="DisplayName">The display name shown in UI. 🎨.</param>
/// <param name="DataType">The .NET type of this property. 📊.</param>
/// <param name="Description">A human-readable description of what this property does. 📝.</param>
/// <param name="IsRequired">Whether this property must be provided. Default is false. ✅.</param>
/// <param name="DefaultValue">The default value if not provided. 💫.</param>
/// <param name="EditorType">The type of UI editor to use. 🖊️.</param>
/// <param name="AllowedValues">Allowed values for dropdown/enum properties. 🎭.</param>
/// <param name="ValidationRules">Immutable array of validation rules. 🛡️.</param>
/// <param name="DisplayMetadata">Additional metadata for UI display. 🎀.</param>
/// <param name="SupportsTemplates">
/// Whether <c>{{…}}</c> references (<c>{{Variable.x}}</c>, <c>{{nodeId.port}}</c>, expressions) are
/// resolved in this property's value at run time. Defaults to <b>false</b> so nothing expands
/// unless a module author opts in — fields that must stay literal, like SQL text, script bodies and
/// connection strings, are safe by default. 🔗.
/// </param>
/// <remarks>
/// <para>
/// CopilotNote: Properties are different from ports! Properties configure the node's
/// behavior, while ports carry data between nodes. Properties are set at design time,
/// while port values flow at runtime~ 💖.
/// </para>
/// <para>
/// Phase 3.5 (V4): <paramref name="SupportsTemplates"/> is the single source of truth for template
/// expansion — the engine uses it to decide what to resolve, and the designer uses it to decide
/// where to offer the <c>{{x}}</c> picker and ƒx builder. Keeping both on one flag means the UI
/// can never invite a binding into a field the engine ignores~ ✨.
/// </para>
/// </remarks>
public record ModulePropertyDefinition(
    string Name,
    string DisplayName,
    Type DataType,
    string? Description = null,
    bool IsRequired = false,
    object? DefaultValue = null,
    PropertyEditorType EditorType = PropertyEditorType.Text,
    Arr<object>? AllowedValues = null,
    Arr<ValidationRule>? ValidationRules = null,
    HashMap<string, string>? DisplayMetadata = null,
    bool SupportsTemplates = false)
{
    /// <summary>
    /// Gets the name of a Boolean property of the same module that turns <see cref="SupportsTemplates"/> off
    /// for this property while it is true: the value then stays exactly as written. Null: there is no such switch.
    /// </summary>
    /// <remarks>Not a constructor parameter, so modules built against an older version keep loading.</remarks>
    public string? TemplatesOffProperty { get; init; }

    /// <summary>
    /// Creates a property definition with name as display name.
    /// </summary>
    /// <param name="name">The property name (also used as display name).</param>
    /// <param name="dataType">The data type.</param>
    /// <param name="isRequired">Whether the property is required.</param>
    /// <returns>A new ModulePropertyDefinition.</returns>
    public static ModulePropertyDefinition Create(string name, Type dataType, bool isRequired = false)
        => new(name, name, dataType, null, isRequired);

    /// <summary>
    /// Creates a property definition for a generic type.
    /// </summary>
    /// <typeparam name="T">The data type.</typeparam>
    /// <param name="name">The property name.</param>
    /// <param name="isRequired">Whether the property is required.</param>
    /// <returns>A new ModulePropertyDefinition.</returns>
    public static ModulePropertyDefinition Create<T>(string name, bool isRequired = false)
        => new(name, name, typeof(T), null, isRequired);
}

/// <summary>
/// 🖊️ Types of property editors for the UI.
/// </summary>
public enum PropertyEditorType
{
    /// <summary>Single-line text input.</summary>
    Text,

    /// <summary>Multi-line text input.</summary>
    MultilineText,

    /// <summary>Numeric input.</summary>
    Number,

    /// <summary>Boolean checkbox.</summary>
    Boolean,

    /// <summary>Dropdown selection.</summary>
    Dropdown,

    /// <summary>File path picker.</summary>
    FilePath,

    /// <summary>Directory path picker.</summary>
    DirectoryPath,

    /// <summary>Connection string editor.</summary>
    ConnectionString,

    /// <summary>Expression editor.</summary>
    Expression,

    /// <summary>JSON editor.</summary>
    Json,

    /// <summary>Code editor.</summary>
    Code,
}

/// <summary>
/// Defines a validation rule for a property value. ✨.
/// </summary>
/// <param name="RuleType">The type of validation to perform. 🎯.</param>
/// <param name="Parameters">Immutable map of parameters for the validation rule. 📊.</param>
/// <param name="ErrorMessage">Custom error message if validation fails. 💬.</param>
public record ValidationRule(
    ValidationRuleType RuleType,
    HashMap<string, object>? Parameters = null,
    string? ErrorMessage = null);

/// <summary>
/// Types of validation rules that can be applied to properties. 🔍.
/// </summary>
public enum ValidationRuleType
{
    /// <summary>Minimum length for strings. 📏.</summary>
    MinLength,

    /// <summary>Maximum length for strings. 📐.</summary>
    MaxLength,

    /// <summary>Minimum value for numbers. ⬇️.</summary>
    Min,

    /// <summary>Maximum value for numbers. ⬆️.</summary>
    Max,

    /// <summary>Regular expression pattern matching. 🔤.</summary>
    Regex,

    /// <summary>Must be one of the allowed values. 🎭.</summary>
    Enum,

    /// <summary>Custom validation expression. 💫.</summary>
    Custom,
}
