// <copyright file="OutboundHttpPresets.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.UI.Client.Settings;

using System.Collections.Generic;

/// <summary>
/// 🌐 A deployment preset for the outbound HTTP setup screen. Applying one only fills the **modes**
/// (the Default mode, and each channel back to "use the default" unless the preset names one);
/// host/range lists and the metadata switch are left alone, and nothing is saved until Save
/// (decided 2026-11-11).
/// </summary>
/// <param name="Key">Stable id (used in test ids).</param>
/// <param name="Title">The button title.</param>
/// <param name="Summary">One line on what it allows.</param>
/// <param name="DefaultMode">The Default layer's mode.</param>
/// <param name="ScriptsMode">Script HTTP's own mode, or null to use the default.</param>
/// <param name="HttpModuleMode">HTTP Request's own mode, or null to use the default.</param>
/// <param name="Hint">What to do next (e.g. which list to fill), shown after applying.</param>
public sealed record OutboundHttpPreset(
    string Key,
    string Title,
    string Summary,
    string DefaultMode,
    string? ScriptsMode,
    string? HttpModuleMode,
    string Hint)
{
    /// <summary>Gets the presets: one per mode, plus Cloud/SaaS with scripts locked down.</summary>
    public static IReadOnlyList<OutboundHttpPreset> All { get; } =
    [
        new("dev", "Dev box", "Anything reachable (cloud metadata still blocked)", "Unrestricted", null, null,
            "Anything except cloud metadata is reachable — don't use this on a shared or internet-facing server."),
        new("saas", "Cloud / SaaS", "The public internet; internal addresses blocked", "PublicOnly", null, null,
            "Internal services are blocked; list any you need under Allowed hosts / Allowed address ranges."),
        new("saas-scripts-locked", "Cloud/SaaS, scripts locked down", "HTTP Request: public internet · Script HTTP: listed hosts only", "PublicOnly", "AllowlistOnly", null,
            "Scripts can only reach what you list: add their hosts to Script HTTP's Allowed hosts."),
        new("onprem", "On-prem integration hub", "Internal addresses; the internet only for listed partners", "InternalOnly", null, null,
            "The internet is blocked: add the partners workflows may call to Allowed hosts."),
        new("dmz", "DMZ / locked down", "Only the hosts and ranges you list", "AllowlistOnly", null, null,
            "Everything is blocked until listed: add every host and range workflows may call to Allowed hosts / Allowed address ranges."),
    ];

    /// <summary>Gets the preset's mode for a channel (<c>HttpModule</c> / <c>Scripts</c>), or null for "use the default".</summary>
    /// <param name="channel">The channel key.</param>
    /// <returns>The mode, or null.</returns>
    public string? ModeFor(string channel) => channel switch
    {
        "Scripts" => this.ScriptsMode,
        "HttpModule" => this.HttpModuleMode,
        _ => this.DefaultMode,
    };
}

/// <summary>
/// 🌐 What a channel's mode will be once the form is saved — the same order the server resolves it
/// in (<c>EffectiveOutboundPolicy.Resolve</c>): the server's channel value, the server's default,
/// the saved channel value, the saved default, then the unconfigured mode.
/// </summary>
public static class OutboundHttpPreview
{
    /// <summary>Resolves a channel's mode from the form.</summary>
    /// <param name="hostChannel">The server's (locked) mode for the channel.</param>
    /// <param name="hostDefault">The server's (locked) default mode.</param>
    /// <param name="editChannel">The channel's mode in the form.</param>
    /// <param name="editDefault">The default mode in the form.</param>
    /// <param name="unconfigured">What an unconfigured channel runs as.</param>
    /// <returns>The mode that will be in force.</returns>
    public static string Mode(string? hostChannel, string? hostDefault, string? editChannel, string? editDefault, string unconfigured)
        => hostChannel ?? hostDefault ?? editChannel ?? editDefault ?? unconfigured;

    /// <summary>What "use the default" means right now: the server's default, else the form's, else the unconfigured mode.</summary>
    /// <param name="hostDefault">The server's (locked) default mode.</param>
    /// <param name="editDefault">The default mode in the form.</param>
    /// <param name="unconfigured">What an unconfigured channel runs as.</param>
    /// <returns>The mode.</returns>
    public static string DefaultMode(string? hostDefault, string? editDefault, string unconfigured)
        => hostDefault ?? editDefault ?? unconfigured;
}
