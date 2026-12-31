// <copyright file="ClusterHoconTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using Akka.Actor;
using Akka.Cluster;
using Akka.Configuration;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Api.Cluster;
using Workflow.Engine.Cluster;
using Xunit;

/// <summary>Phase 4.4.0 — the HOCON for a clustered node, and the single-node path staying untouched.</summary>
public sealed class ClusterHoconTests
{
    private static ClusterOptions Options() => new()
    {
        Enabled = true,
        Hostname = "node1.example",
        Port = 4053,
        PublicHostname = "node1.public.example",
        SeedNodes = { "akka.tcp://dotflow@node1.example:4053", "akka.tcp://dotflow@node2.example:4053", "akka.tcp://dotflow@node3.example:4053" },
        Roles = { "api" },
        MinimumMembers = 3,
    };

    [Fact]
    public void TheConfig_SelectsTheClusterProviderAndClassicRemoting()
    {
        var config = ClusterHocon.Build(Options());

        config.GetString("akka.actor.provider").Should().Be("cluster");
        config.GetString("akka.remote.dot-netty.tcp.hostname").Should().Be("node1.example");
        config.GetInt("akka.remote.dot-netty.tcp.port").Should().Be(4053);
        config.GetString("akka.remote.dot-netty.tcp.public-hostname").Should().Be("node1.public.example");
        config.HasPath("akka.remote.artery.canonical").Should().BeFalse(because: "Artery is experimental upstream");
        config.GetBoolean("akka.remote.artery.enabled", false).Should().BeFalse();
    }

    [Fact]
    public void TheConfig_CarriesSeedsRolesAndTheMinimum()
    {
        var config = ClusterHocon.Build(Options());

        config.GetStringList("akka.cluster.seed-nodes").Should().Equal(Options().SeedNodes);
        config.GetStringList("akka.cluster.roles").Should().Equal("api");
        config.GetInt("akka.cluster.min-nr-of-members").Should().Be(3);
    }

    [Fact]
    public void TheConfig_SetsSplitBrainResolverKeepMajorityExplicitly()
    {
        var config = ClusterHocon.Build(Options());

        config.GetString("akka.cluster.downing-provider-class").Should().Be("Akka.Cluster.SBR.SplitBrainResolverProvider, Akka.Cluster");
        config.GetString("akka.cluster.split-brain-resolver.active-strategy").Should().Be("keep-majority");
        config.GetString("akka.cluster.split-brain-resolver.stable-after").Should().Be("20s");
    }

    [Fact]
    public void TheConfig_DoesNotLetCoordinatedShutdownExitTheProcess()
    {
        ClusterHocon.Build(Options()).GetBoolean("akka.coordinated-shutdown.exit-clr", true).Should().BeFalse();
    }

    [Fact]
    public void TheConfig_IncludesTheMessagePackSerializerBindings()
    {
        var config = ClusterHocon.Build(Options());

        config.GetString("akka.actor.serializers.messagepack").Should().Contain("WorkflowMessagePackSerializer");
    }

    [Fact]
    public void BothDefaultRoles_AreUsedWhenNoneAreConfigured()
    {
        var options = Options();
        options.Roles.Clear();

        ClusterHocon.Build(options).GetStringList("akka.cluster.roles").Should().BeEquivalentTo("api", "worker");
    }

    [Fact]
    public void AHostileValue_CannotInjectHocon()
    {
        var options = Options();
        options.Hostname = "evil\"\n  akka.cluster.roles = [\"pwned\"]\n  x = \"";

        // The builder refuses control characters outright; validation refuses the rest.
        var build = () => ClusterHocon.Build(options);

        build.Should().Throw<ArgumentException>();
        options.Validate().Should().NotBeEmpty();

        options.Hostname = "quote\"inside";
        ClusterHocon.Build(options).GetString("akka.remote.dot-netty.tcp.hostname").Should().Be("quote\"inside");
        ClusterHocon.Build(options).GetStringList("akka.cluster.roles").Should().Equal("api");
    }

    [Fact]
    public void Disabled_CreatesALocalSystemWithNoRemotingAndNoClusterExtension()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Cluster:Enabled"] = "false" }).Build();
        using var provider = new ServiceCollection().AddDotFlowActorSystem(configuration).BuildServiceProvider();

        var system = provider.GetRequiredService<ActorSystem>();

        system.Name.Should().Be("dotflow");
        system.Settings.Config.GetString("akka.actor.provider").Should().Contain("LocalActorRefProvider");
        system.Settings.HasCluster.Should().BeFalse();
        system.Settings.Config.HasPath("akka.remote.dot-netty.tcp.port").Should().BeFalse(because: "no remoting transport is loaded");
        provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().Should().BeEmpty();
    }

    [Fact]
    public void Enabled_WithInvalidOptions_RefusesToStart()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Cluster:Enabled"] = "true" }).Build();

        var act = () => new ServiceCollection().AddDotFlowActorSystem(configuration);

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("SeedNodes");
    }
}
