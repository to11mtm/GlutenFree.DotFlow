// <copyright file="ClusterFormationTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using Akka.Actor;
using Akka.Cluster;
using FluentAssertions;
using Workflow.Api.Cluster;
using Workflow.Engine.Cluster;
using Xunit;

/// <summary>Phase 4.4.0 / 4.4.7 — a real three-node cluster on loopback with OS-assigned ports.</summary>
[Collection(ClusterCollection.Name)]
public sealed class ClusterFormationTests : IAsyncLifetime
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);
    private readonly List<ActorSystem> systems = new();

    public async Task InitializeAsync() => await Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await Task.WhenAll(this.systems.Select(s => s.Terminate()));
    }

    [Fact]
    public async Task ThreeNodes_FormACluster_AndAllReachUp()
    {
        await this.StartClusterAsync();

        foreach (var system in this.systems)
        {
            var status = ClusterStatus.Capture(Cluster.Get(system));
            status.SelfStatus.Should().Be("Up");
            status.Members.Should().HaveCount(3).And.OnlyContain(m => m.Status == "Up" && m.Reachable);
            status.Members.Should().OnlyContain(m => m.Roles.Contains("api") && m.Roles.Contains("worker"));
            status.Leader.Should().NotBeNull();
            status.Unreachable.Should().BeEmpty();
            status.Ready.Should().BeTrue();
        }
    }

    [Fact]
    public async Task EveryUpNode_ReportsReady_ThroughTheHealthCheck()
    {
        await this.StartClusterAsync();

        foreach (var system in this.systems)
        {
            var result = await new ClusterReadinessHealthCheck(system).CheckHealthAsync(new(), CancellationToken.None);
            result.Status.Should().Be(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy);
        }
    }

    [Fact]
    public async Task ALeavingNode_StopsBeingReady_WhileTheOthersStayReady()
    {
        await this.StartClusterAsync();
        var leaving = this.systems[2];
        var cluster = Cluster.Get(leaving);
        var observed = new List<ClusterStatus>();

        cluster.Leave(cluster.SelfAddress);
        var until = DateTime.UtcNow + Deadline;
        while (!cluster.IsTerminated && DateTime.UtcNow < until)
        {
            observed.Add(ClusterStatus.Capture(cluster));
            await Task.Delay(5);
        }

        observed.Should().Contain(s => !s.Ready, because: "a node that is leaving must report not ready");
        observed.Should().NotContain(s => s.Ready && s.SelfStatus != "Up");

        var check = await new ClusterReadinessHealthCheck(leaving).CheckHealthAsync(new(), CancellationToken.None);
        check.Status.Should().Be(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy);

        foreach (var stayer in this.systems.Take(2))
        {
            await Eventually(() => ClusterStatus.Capture(Cluster.Get(stayer)) is { Ready: true } s && s.Members.Count == 2);
        }
    }

    [Theory]
    [InlineData(MemberStatus.Up, false, true)]
    [InlineData(MemberStatus.Joining, false, false)]
    [InlineData(MemberStatus.WeaklyUp, false, false)]
    [InlineData(MemberStatus.Leaving, false, false)]
    [InlineData(MemberStatus.Exiting, false, false)]
    [InlineData(MemberStatus.Down, false, false)]
    [InlineData(MemberStatus.Removed, false, false)]
    [InlineData(MemberStatus.Up, true, false)]
    public void Readiness_FollowsTheNodesOwnStatus(MemberStatus status, bool terminated, bool expected)
    {
        var members = new[]
        {
            new ClusterMemberStatus("a", status.ToString(), new[] { "api" }, true, true),
            new ClusterMemberStatus("b", "Up", new[] { "api" }, false, true),
            new ClusterMemberStatus("c", "Up", new[] { "api" }, false, true),
        };

        ClusterStatus.Evaluate(terminated, status, members).Ready.Should().Be(expected);
    }

    [Fact]
    public void ANodeCutOffFromTheMajority_IsNotReady()
    {
        var members = new[]
        {
            new ClusterMemberStatus("a", "Up", new[] { "api" }, true, true),
            new ClusterMemberStatus("b", "Up", new[] { "api" }, false, false),
            new ClusterMemberStatus("c", "Up", new[] { "api" }, false, false),
        };
        var oneDown = new[] { members[0], members[1] with { Reachable = true }, members[2] with { Reachable = false } };

        ClusterStatus.Evaluate(false, MemberStatus.Up, members).Ready.Should().BeFalse();
        ClusterStatus.Evaluate(false, MemberStatus.Up, oneDown).Ready.Should().BeTrue(because: "two of three is still a majority");
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Deadline;
        while (!condition())
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException("The condition was not met in time.");
            }

            await Task.Delay(50);
        }
    }

    private async Task StartClusterAsync()
    {
        // The first node has no seed to name (its port is assigned by the OS), so it joins itself;
        // the other two go through the real seed-node configuration pointing at it.
        var first = ActorSystem.Create(ClusterOptions.SystemName, ClusterHocon.Build(Node(Array.Empty<string>())));
        this.systems.Add(first);
        var firstCluster = Cluster.Get(first);
        firstCluster.Join(firstCluster.SelfAddress);
        var seed = firstCluster.SelfAddress.ToString();

        for (var i = 0; i < 2; i++)
        {
            var options = Node(new[] { seed });
            options.Validate().Should().OnlyContain(e => e.Contains("Port"), because: "only the OS-assigned test port is invalid");
            this.systems.Add(ActorSystem.Create(ClusterOptions.SystemName, ClusterHocon.Build(options)));
        }

        await Eventually(() => this.systems.All(s =>
        {
            var state = Cluster.Get(s).State;
            return state.Members.Count == 3 && state.Members.All(m => m.Status == MemberStatus.Up);
        }));
    }

    private static ClusterOptions Node(string[] seeds)
    {
        var options = new ClusterOptions { Enabled = true, Hostname = "127.0.0.1", Port = 0, MinimumMembers = 3 };
        options.SeedNodes.AddRange(seeds);
        return options;
    }
}
