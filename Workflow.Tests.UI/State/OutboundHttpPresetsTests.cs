// <copyright file="OutboundHttpPresetsTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.UI.State;

using System.Linq;
using FluentAssertions;
using Workflow.UI.Client.Settings;
using Xunit;

/// <summary>
/// The setup screen's presets (one per mode, plus Cloud/SaaS with scripts locked down) and its
/// "after saving" preview, which must resolve a mode in the server's order.
/// </summary>
public sealed class OutboundHttpPresetsTests
{
    [Fact]
    public void ThePresets_AreOnePerMode_PlusScriptsLockedDown()
    {
        OutboundHttpPreset.All.Select(p => (p.Key, p.DefaultMode, p.ScriptsMode, p.HttpModuleMode)).Should().Equal(
            ("dev", "Unrestricted", null, null),
            ("saas", "PublicOnly", null, null),
            ("saas-scripts-locked", "PublicOnly", "AllowlistOnly", null),
            ("onprem", "InternalOnly", null, null),
            ("dmz", "AllowlistOnly", null, null));
    }

    [Theory]
    [InlineData("AllowlistOnly", "InternalOnly", "Unrestricted", "PublicOnly", "AllowlistOnly")] // the server's channel value wins
    [InlineData(null, "InternalOnly", "Unrestricted", "PublicOnly", "InternalOnly")] // then the server's default — even over the form's channel value
    [InlineData(null, null, "Unrestricted", "PublicOnly", "Unrestricted")] // then the form's channel value
    [InlineData(null, null, null, "AllowlistOnly", "AllowlistOnly")] // then the form's default
    [InlineData(null, null, null, null, "PublicOnly")] // then the unconfigured mode
    public void ThePreview_ResolvesInTheServersOrder(string? hostChannel, string? hostDefault, string? editChannel, string? editDefault, string expected)
    {
        OutboundHttpPreview.Mode(hostChannel, hostDefault, editChannel, editDefault, "PublicOnly").Should().Be(expected);
    }

    [Theory]
    [InlineData("InternalOnly", "Unrestricted", "InternalOnly")]
    [InlineData(null, "Unrestricted", "Unrestricted")]
    [InlineData(null, null, "PublicOnly")]
    public void UseTheDefault_MeansTheServersDefault_ElseTheForms_ElseUnconfigured(string? hostDefault, string? editDefault, string expected)
    {
        OutboundHttpPreview.DefaultMode(hostDefault, editDefault, "PublicOnly").Should().Be(expected);
    }
}
