// <copyright file="ModuleContracts.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Contracts.Modules;

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Workflow.Core.Models;
using Workflow.Modules.Abstractions;

/// <summary>
/// 🔌 Phase 2.7.3 — Serializable projection of a module <see cref="PortDefinition"/> (input/output)~ ✨.
/// </summary>
/// <param name="Name">The unique port name used in connections.</param>
/// <param name="DisplayName">The UI display name.</param>
/// <param name="DataType">The .NET data type rendered as a stable string.</param>
/// <param name="Description">Optional human-readable description.</param>
/// <param name="IsRequired">Whether the port must be connected.</param>
/// <param name="DefaultValue">Optional default value (for optional inputs), as JSON.</param>
/// <param name="IsStreaming">Whether the port carries a stream of items (Phase 5.1). 🌊.</param>
public sealed record PortDefinitionDto(
    string Name,
    string DisplayName,
    string? DataType,
    string? Description,
    bool IsRequired,
    JsonElement? DefaultValue,
    bool IsStreaming = false)
{
    /// <summary>Projects a <see cref="PortDefinition"/> into its DTO~ 🔌.</summary>
    /// <param name="port">The domain port definition.</param>
    /// <returns>A serializable <see cref="PortDefinitionDto"/>.</returns>
    public static PortDefinitionDto From(PortDefinition port)
        => new(
            port.Name,
            port.DisplayName,
            JsonTypeHelpers.TypeName(port.DataType),
            port.Description,
            port.IsRequired,
            ModuleJson.ToElement(port.DefaultValue),
            port.IsStreaming);
}

/// <summary>
/// ⚙️ Phase 2.7.3 — Serializable projection of a module <see cref="ModulePropertyDefinition"/>~ ✨.
/// </summary>
/// <param name="Name">The unique property name.</param>
/// <param name="DisplayName">The UI display name.</param>
/// <param name="DataType">The .NET data type rendered as a stable string.</param>
/// <param name="Description">Optional human-readable description.</param>
/// <param name="IsRequired">Whether the property must be provided.</param>
/// <param name="DefaultValue">Optional default value, as JSON.</param>
/// <param name="EditorType">The UI editor type rendered as a string.</param>
/// <param name="AllowedValues">Optional allowed values (dropdown/enum), as JSON.</param>
/// <param name="SupportsTemplates">
/// Whether <c>{{…}}</c> bindings are resolved in this property at run time. The designer uses this
/// to decide where to offer the token picker and ƒx builder, so the affordance can never appear on
/// a field the engine leaves literal~ 🔗.
/// </param>
/// <param name="TemplatesOffProperty">The Boolean property that turns this off while it is true, if there is one.</param>
public sealed record ModulePropertyDefinitionDto(
    string Name,
    string DisplayName,
    string? DataType,
    string? Description,
    bool IsRequired,
    JsonElement? DefaultValue,
    string EditorType,
    IReadOnlyList<JsonElement>? AllowedValues,
    bool SupportsTemplates = false,
    string? TemplatesOffProperty = null)
{
    /// <summary>Projects a <see cref="ModulePropertyDefinition"/> into its DTO~ ⚙️.</summary>
    /// <param name="property">The domain property definition.</param>
    /// <returns>A serializable <see cref="ModulePropertyDefinitionDto"/>.</returns>
    public static ModulePropertyDefinitionDto From(ModulePropertyDefinition property)
        => new(
            property.Name,
            property.DisplayName,
            JsonTypeHelpers.TypeName(property.DataType),
            property.Description,
            property.IsRequired,
            ModuleJson.ToElement(property.DefaultValue),
            property.EditorType.ToString(),
            property.AllowedValues is { } allowed
                ? allowed.Select(v => ModuleJson.ToElement(v) ?? default).ToList()
                : null,
            property.SupportsTemplates,
            property.TemplatesOffProperty);
}

/// <summary>
/// 📐 Phase 2.7.3 — Serializable projection of a module's <see cref="ModuleSchema"/>~ ✨.
/// </summary>
/// <param name="Inputs">Input port DTOs.</param>
/// <param name="Outputs">Output port DTOs.</param>
/// <param name="Properties">Configuration property DTOs.</param>
/// <param name="StreamShape">
/// How the module streams — <c>"perItem"</c>, <c>"wholeStream"</c>, or null when it isn't
/// stream-capable. Lives on the schema (not just the details DTO) because the designer resolves
/// nodes through a schema-only lookup, and its worker/ordering lints need this. 🧩.
/// </param>
public sealed record ModuleSchemaDto(
    IReadOnlyList<PortDefinitionDto> Inputs,
    IReadOnlyList<PortDefinitionDto> Outputs,
    IReadOnlyList<ModulePropertyDefinitionDto> Properties,
    string? StreamShape = null)
{
    /// <summary>Projects a <see cref="ModuleSchema"/> into its DTO~ 📐.</summary>
    /// <param name="schema">The domain schema.</param>
    /// <param name="streamShape">The module's streaming shape, when it has one.</param>
    /// <returns>A serializable <see cref="ModuleSchemaDto"/>.</returns>
    public static ModuleSchemaDto From(ModuleSchema schema, string? streamShape = null)
        => new(
            schema.Inputs.Select(PortDefinitionDto.From).ToList(),
            schema.Outputs.Select(PortDefinitionDto.From).ToList(),
            schema.Properties.Select(ModulePropertyDefinitionDto.From).ToList(),
            streamShape);

    /// <summary>Projects a module's schema, carrying its streaming shape~ 🌊.</summary>
    /// <param name="module">The module.</param>
    /// <returns>A serializable <see cref="ModuleSchemaDto"/>.</returns>
    public static ModuleSchemaDto From(IWorkflowModule module)
        => From(module?.Schema ?? ModuleSchema.Empty, StreamShapeOf(module));

    /// <summary>Names a module's streaming shape, or null when it isn't stream-capable~ 🧩.</summary>
    /// <param name="module">The module.</param>
    /// <returns><c>"perItem"</c>, <c>"wholeStream"</c>, or null.</returns>
    public static string? StreamShapeOf(IWorkflowModule? module)
        => module switch
        {
            IStreamItemProcessor => "perItem",
            IStreamingWorkflowModule => "wholeStream",
            _ => null,
        };
}

/// <summary>
/// 📦 Phase 2.7.3 — Lightweight module summary (no schema) for list endpoints~ ✨.
/// </summary>
/// <param name="Id">The module id.</param>
/// <param name="DisplayName">The UI display name.</param>
/// <param name="Category">The palette category.</param>
/// <param name="Description">What the module does.</param>
/// <param name="Icon">The icon identifier.</param>
/// <param name="Version">The module version as a string.</param>
/// <param name="Enabled">Whether the resolved version is enabled.</param>
/// <param name="StreamCapable">Whether the module can run as a streaming stage (Phase 5.1). 🌊.</param>
public sealed record ModuleSummaryDto(
    string Id,
    string DisplayName,
    string Category,
    string Description,
    string Icon,
    string? Version,
    bool Enabled = true,
    bool StreamCapable = false)
{
    /// <summary>
    /// 🔏 Stage 7.4 — gets the installed package's trust (who signed it, whether they're trusted,
    /// whether its files changed on disk); null for built-in modules.
    /// </summary>
    public ModuleTrustDto? Trust { get; init; }

    /// <summary>Projects an <see cref="IWorkflowModule"/> into a summary DTO~ 📦.</summary>
    /// <param name="module">The module.</param>
    /// <param name="enabled">Whether the resolved version is enabled.</param>
    /// <returns>A serializable <see cref="ModuleSummaryDto"/>.</returns>
    public static ModuleSummaryDto From(IWorkflowModule module, bool enabled = true)
        => new(
            module.ModuleId,
            module.DisplayName,
            module.Category,
            module.Description,
            module.Icon,
            JsonTypeHelpers.VersionString(module.Version),
            enabled,
            module is IStreamingWorkflowModule);
}

/// <summary>
/// 📦 Phase 2.7.3 — Full module details (summary + schema + dependencies) for the by-id endpoint~ ✨.
/// </summary>
/// <param name="Id">The module id.</param>
/// <param name="DisplayName">The UI display name.</param>
/// <param name="Category">The palette category.</param>
/// <param name="Description">What the module does.</param>
/// <param name="Icon">The icon identifier.</param>
/// <param name="Version">The module version as a string.</param>
/// <param name="Schema">The module schema (ports + properties).</param>
/// <param name="Dependencies">Module ids this module depends on.</param>
/// <param name="Enabled">Whether the resolved version is enabled (Phase 2.8.2).</param>
/// <param name="AvailableVersions">All installed versions of this module id (Phase 2.8.2).</param>
/// <param name="StreamCapable">Whether the module can run as a streaming stage (Phase 5.1). 🌊.</param>
/// <param name="StreamShape">
/// How the module streams — <c>"perItem"</c> (engine drives the loop, so <c>maxWorkers</c> applies),
/// <c>"wholeStream"</c> (module drives its own loop, always single-worker), or null when the module
/// isn't stream-capable. Replaces the 5.1.0 <c>cardinality</c> field, which D25 left without a
/// purpose (phase-plan Q7). 🧩.
/// </param>
public sealed record ModuleDetailsDto(
    string Id,
    string DisplayName,
    string Category,
    string Description,
    string Icon,
    string? Version,
    ModuleSchemaDto Schema,
    IReadOnlyList<string> Dependencies,
    bool Enabled = true,
    IReadOnlyList<string>? AvailableVersions = null,
    bool StreamCapable = false,
    string? StreamShape = null)
{
    /// <summary>Projects an <see cref="IWorkflowModule"/> into a details DTO~ 📦.</summary>
    /// <param name="module">The module.</param>
    /// <param name="enabled">Whether the resolved version is enabled.</param>
    /// <param name="availableVersions">All installed versions of this module id.</param>
    /// <returns>A serializable <see cref="ModuleDetailsDto"/>.</returns>
    public static ModuleDetailsDto From(
        IWorkflowModule module,
        bool enabled = true,
        IReadOnlyList<string>? availableVersions = null)
        => new(
            module.ModuleId,
            module.DisplayName,
            module.Category,
            module.Description,
            module.Icon,
            JsonTypeHelpers.VersionString(module.Version),
            ModuleSchemaDto.From(module),
            module.Dependencies.ToList(),
            enabled,
            availableVersions,
            module is IStreamingWorkflowModule,
            ModuleSchemaDto.StreamShapeOf(module));
}

/// <summary>
/// 📦 Phase 2.8.5 — The result of installing a module package (details + warnings)~ ✨.
/// </summary>
/// <param name="Module">The installed module's details.</param>
/// <param name="Warnings">Non-fatal advisories (missing hashes, schema-compat, signature).</param>
/// <param name="Modules">§9.7: every module id the package installed (one for a single-module package).</param>
public sealed record ModuleInstallResultDto(ModuleDetailsDto Module, IReadOnlyList<string> Warnings, IReadOnlyList<string>? Modules = null)
{
    /// <summary>🔏 Stage 7.4 — gets who signed the package and whether they're trusted.</summary>
    public ModuleTrustDto? Trust { get; init; }
}

/// <summary>🔏 Stage 7.4 — an installed package's trust, as last checked.</summary>
/// <param name="Status"><c>verified</c>, <c>keyPinOnly</c>, <c>unsigned</c>, <c>untrusted</c> or <c>changedOnDisk</c>.</param>
/// <param name="Publisher">The signing publisher, when signed.</param>
/// <param name="Thumbprint">The signer certificate's SHA-256 thumbprint, when signed.</param>
/// <param name="TrustSource"><c>pinnedCertificate</c> or <c>certificateAuthority</c> when verified; otherwise null.</param>
/// <param name="Messages">Why it's less than verified, if it is.</param>
/// <param name="CheckedAt">When it was checked (install, startup or hot reload).</param>
public sealed record ModuleTrustDto(
    string Status,
    string? Publisher,
    string? Thumbprint,
    string? TrustSource,
    IReadOnlyList<string> Messages,
    DateTimeOffset CheckedAt)
{
    /// <summary>Projects the installer's trust info.</summary>
    /// <param name="trust">The trust info.</param>
    /// <returns>The DTO, or null.</returns>
    public static ModuleTrustDto? From(Workflow.Modules.Security.ModuleTrustInfo? trust)
        => trust is null
            ? null
            : new(
                System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(trust.Trust.ToString()),
                trust.Publisher,
                trust.Thumbprint,
                trust.TrustSource == Workflow.Modules.Security.PackageTrustSource.None
                    ? null
                    : System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(trust.TrustSource.ToString()),
                trust.Messages,
                trust.CheckedAt);
}

/// <summary>
/// 🔘 Phase 2.8.5 — The result of an enable/disable toggle~ ✨.
/// </summary>
/// <param name="ModuleId">The module id.</param>
/// <param name="Enabled">The new enabled state.</param>
/// <param name="AffectedVersions">The versions whose state changed.</param>
public sealed record ModuleToggleResultDto(string ModuleId, bool Enabled, IReadOnlyList<string> AffectedVersions);

/// <summary>
/// 🔤 Internal helper — serializes an arbitrary CLR value (module default/allowed values) into a
/// <see cref="JsonElement"/> for the DTO layer, never throwing on odd values~ ✨.
/// </summary>
internal static class ModuleJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Serializes a CLR value to a nullable <see cref="JsonElement"/>~ 🔤.</summary>
    /// <param name="value">The value (may be <c>null</c>).</param>
    /// <returns>A <see cref="JsonElement"/>, or <c>null</c> when the value is <c>null</c>.</returns>
    public static JsonElement? ToElement(object? value)
    {
        if (value is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.SerializeToElement(value, Options);
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(value.ToString(), Options);
        }
    }
}
