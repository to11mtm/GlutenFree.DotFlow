// <copyright file="ClusterPlacementLifecycleTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using Akka.Cluster.Sharding;
using FluentAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Workflow.Api.Cluster;
using Workflow.Api.Security;
using Workflow.Engine.Cluster;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Sqlite;
using Xunit;

/// <summary>Phase 4.4 — the sharding settings, the startup checks and the self-removal watcher.</summary>
public sealed class ClusterShardingSettingsTests
{
    private static ClusterOptions Options() => new() { Enabled = true, Hostname = "node1.example", Port = 4053, SeedNodes = { "akka.tcp://dotflow@node1.example:4053" } };

    [Fact]
    public void TheShardingSettings_AreExplicit()
    {
        var config = ClusterHocon.Build(Options());

        config.GetString("akka.cluster.sharding.state-store-mode").Should().Be("ddata");
        config.GetBoolean("akka.cluster.sharding.remember-entities", true).Should().BeFalse();
        config.GetString("akka.cluster.sharding.passivate-idle-entity-after").Should().Be("off");
        config.GetString("akka.cluster.sharding.role").Should().Be("worker");
        config.GetString("akka.cluster.down-removal-margin").Should().Be(ClusterHocon.SplitBrainStableAfter);
    }

    [Fact]
    public void TheShardHandoff_IsGivenLongerThanItsEntitiesNeed_ToStop()
    {
        var config = ClusterHocon.Build(Options());

        var handoff = config.GetTimeSpan("akka.cluster.sharding.handoff-timeout");
        var phase = config.GetTimeSpan("akka.coordinated-shutdown.phases.cluster-sharding-shutdown-region.timeout");

        phase.Should().BeGreaterThan(handoff, because: "the phase that waits for the handoff must not give up before the handoff is forced");
        handoff.Should().BeGreaterThan(TimeSpan.FromSeconds(10), because: "Akka's default shutdown phase (10s) is what this setting replaces");
    }

    [Fact]
    public void TheShardCount_IsFixed()
    {
        ExecutionShards.NumberOfShards.Should().Be(100);
    }
}

/// <summary>Phase 4.4 — what a clustered node checks at startup.</summary>
public sealed class ClusterStartupChecksTests
{
    [Fact]
    public void NoProvider_OrNoOwnershipStore_IsAClearError()
    {
        ClusterStartupChecks.Errors(null).Should().ContainSingle().Which.Should().Contain("no persistence provider");

        var provider = new Mock<IPersistenceProvider>();
        provider.SetupGet(p => p.ProviderName).Returns("nats");
        provider.SetupGet(p => p.ExecutionOwnership).Returns((IExecutionOwnershipStore?)null);
        ClusterStartupChecks.Errors(provider.Object).Should().ContainSingle().Which.Should().Contain("'nats'").And.Contain("ownership store");
    }

    [Fact]
    public void AProviderWithAnOwnershipStore_HasNoErrors()
    {
        ClusterStartupChecks.Errors(new SqlitePersistenceProvider("Data Source=:memory:")).Should().BeEmpty();
    }

    [Fact]
    public void Sqlite_WarnsThatItCannotBeSharedBetweenMachines()
    {
        var keys = new DataProtectionKeyStatus(DataProtectionKeyStorage.PersistenceStore, "store", null);

        ClusterStartupChecks.Warnings(new SqlitePersistenceProvider("Data Source=:memory:"), keys)
            .Should().Contain(w => w.Contains("SQLite") && w.Contains("can't be shared between machines"));
    }

    [Fact]
    public void KeysThatAreNotShared_Warn()
    {
        var provider = new Mock<IPersistenceProvider>();
        provider.SetupGet(p => p.ProviderName).Returns("postgres");

        ClusterStartupChecks.Warnings(provider.Object, new DataProtectionKeyStatus(DataProtectionKeyStorage.Default, "default", "dangerous"))
            .Should().ContainSingle().Which.Should().Contain("not shared between nodes");
        ClusterStartupChecks.Warnings(provider.Object, new DataProtectionKeyStatus(DataProtectionKeyStorage.PersistenceStore, "memory", "keys are in memory"))
            .Should().ContainSingle().Which.Should().Contain("not shared between nodes");
        ClusterStartupChecks.Warnings(provider.Object, null).Should().ContainSingle().Which.Should().Contain("unknown");
        ClusterStartupChecks.Warnings(provider.Object, new DataProtectionKeyStatus(DataProtectionKeyStorage.PersistenceStore, "store", null)).Should().BeEmpty();
    }
}

/// <summary>Phase 4.4 — a downed node stops its host; a normal shutdown does not count.</summary>
[Collection(ClusterCollection.Name)]
public sealed class ClusterSelfRemovalWatcherTests : IAsyncLifetime
{
    private ClusterHarness harness = null!;

    public async Task InitializeAsync() => this.harness = await ClusterHarness.CreateAsync();

    public async Task DisposeAsync() => await this.harness.DisposeAsync();

    [Fact]
    public async Task ADownedNode_StopsItsHost()
    {
        var n1 = await this.harness.AddNodeAsync("n1", startSharding: false);
        var n2 = await this.harness.AddNodeAsync("n2", startSharding: false);
        var lifetime = new FakeLifetime();
        _ = new ClusterSelfRemovalWatcher(n2.System, lifetime, NullLogger.Instance);

        n1.System.AsCluster().Down(n2.System.AsCluster().SelfAddress);

        await ClusterHarness.Eventually(() => lifetime.StopCalls > 0, 60, "the downed node asks its host to stop");
    }

    [Fact]
    public async Task ANormalHostShutdown_LeavingTheCluster_DoesNotStopTheHostAgain()
    {
        var n1 = await this.harness.AddNodeAsync("n1", startSharding: false);
        var n2 = await this.harness.AddNodeAsync("n2", startSharding: false);
        var lifetime = new FakeLifetime();
        _ = new ClusterSelfRemovalWatcher(n2.System, lifetime, NullLogger.Instance);

        lifetime.BeginStopping();
        var cluster = n2.System.AsCluster();
        cluster.Leave(cluster.SelfAddress);

        await ClusterHarness.Eventually(() => cluster.IsTerminated, 60, "the node left");
        await Task.Delay(500);
        lifetime.StopCalls.Should().Be(0);
    }

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource stopping = new();
        private int stopCalls;

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => this.stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public int StopCalls => Volatile.Read(ref this.stopCalls);

        public void BeginStopping() => this.stopping.Cancel();

        public void StopApplication() => Interlocked.Increment(ref this.stopCalls);
    }
}
