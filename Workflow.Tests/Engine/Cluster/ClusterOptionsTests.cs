// <copyright file="ClusterOptionsTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Workflow.Engine.Cluster;
using Xunit;

/// <summary>Phase 4.4.0 — the Cluster section is validated at startup with clear errors.</summary>
public sealed class ClusterOptionsTests
{
    private static ClusterOptions Valid() => new()
    {
        Enabled = true,
        Hostname = "node1.example",
        Port = 4053,
        SeedNodes = { "akka.tcp://dotflow@node1.example:4053", "akka.tcp://dotflow@node2.example:4053", "akka.tcp://dotflow@node3.example:4053" },
    };

    [Fact]
    public void Disabled_IsAlwaysValid_EvenWithGarbage()
    {
        var options = new ClusterOptions { Enabled = false, Port = -5, SeedNodes = { "nonsense" } };

        options.Validate().Should().BeEmpty();
        options.GetWarnings().Should().BeEmpty();
    }

    [Fact]
    public void Defaults_AreOffWithBothRolesAndAMinimumOfThree()
    {
        var options = new ClusterOptions();

        options.Enabled.Should().BeFalse();
        options.EffectiveRoles.Should().BeEquivalentTo(new[] { "api", "worker" });
        options.MinimumMembers.Should().Be(3);
    }

    [Fact]
    public void TheDrainTimeout_DefaultsToThirtySeconds_AndZeroIsAllowed()
    {
        var options = Valid();

        options.DrainTimeoutSeconds.Should().Be(30);
        options.DrainTimeout.Should().Be(TimeSpan.FromSeconds(30));
        options.DrainTimeoutSeconds = 0;
        options.Validate().Should().BeEmpty();
        options.DrainTimeout.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void ANegativeDrainTimeout_IsRejected_NamingTheSetting()
    {
        var options = Valid();
        options.DrainTimeoutSeconds = -1;

        options.Validate().Should().ContainSingle().Which.Should().Contain("Cluster:DrainTimeoutSeconds");
    }

    [Fact]
    public void AValidEnabledConfiguration_PassesWithoutWarnings()
    {
        var options = Valid();

        options.Validate().Should().BeEmpty();
        options.GetWarnings().Should().BeEmpty();
        options.ThrowIfInvalid();
    }

    [Fact]
    public void ConfiguredRoles_ReplaceTheDefaults_WhenBound()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cluster:Roles:0"] = "api",
        }).Build();
        var options = new ClusterOptions();
        config.GetSection("Cluster").Bind(options);

        options.EffectiveRoles.Should().Equal("api");
    }

    [Fact]
    public void NoSeedNodes_IsRejected()
    {
        var options = Valid();
        options.SeedNodes.Clear();

        options.Validate().Should().ContainSingle().Which.Should().Contain("SeedNodes");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void ABadPort_IsRejected(int port)
    {
        var options = Valid();
        options.Port = port;

        options.Validate().Should().ContainSingle().Which.Should().Contain("Port");
    }

    [Theory]
    [InlineData("not an address")]
    [InlineData("node1:4053")]
    [InlineData("akka.tcp://dotflow@node1")]
    [InlineData("akka.tcp://dotflow@:4053")]
    [InlineData("akka://dotflow@node1:4053")]
    public void AMalformedSeed_IsRejected(string seed)
    {
        var options = Valid();
        options.SeedNodes[0] = seed;

        options.Validate().Should().ContainSingle().Which.Should().Contain(seed);
    }

    [Fact]
    public void ASeedWithAnotherSystemName_IsRejected()
    {
        var options = Valid();
        options.SeedNodes[0] = "akka.tcp://other@node1.example:4053";

        options.Validate().Should().ContainSingle().Which.Should().Contain("system name 'other'");
    }

    [Fact]
    public void AMissingHostname_IsRejected()
    {
        var options = Valid();
        options.Hostname = null;

        options.Validate().Should().ContainSingle().Which.Should().Contain("Hostname");
    }

    [Theory]
    [InlineData("host\"; evil = 1 \"")]
    [InlineData("host name")]
    [InlineData("a\nb")]
    public void HostnamesAndRoles_ThatCouldCarryHocon_AreRejected(string value)
    {
        var host = Valid();
        host.Hostname = value;
        var role = Valid();
        role.Roles.Add(value);

        host.Validate().Should().NotBeEmpty();
        role.Validate().Should().NotBeEmpty();
    }

    [Fact]
    public void ThrowIfInvalid_ListsEveryProblem()
    {
        var options = new ClusterOptions { Enabled = true, Port = 0 };

        var act = options.ThrowIfInvalid;

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("Hostname").And.Contain("Port").And.Contain("SeedNodes");
    }

    [Theory]
    [InlineData(1, 3)]
    [InlineData(2, 3)]
    [InlineData(3, 2)]
    public void FewerThanThreeMembers_Warns(int seeds, int minimum)
    {
        var options = Valid();
        options.SeedNodes.RemoveRange(seeds, options.SeedNodes.Count - seeds);
        options.MinimumMembers = minimum;

        options.GetWarnings().Should().ContainSingle().Which.Should().Contain("unsupported for high availability");
    }
}
