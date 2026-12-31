// <copyright file="ActiveExecutorsTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine;

using System;
using Akka.Actor;
using Akka.TestKit.Xunit2;
using FluentAssertions;
using Workflow.Engine.Actors;
using Xunit;

/// <summary>The supervisor's two ways to find an executor stay in step.</summary>
public sealed class ActiveExecutorsTests : TestKit
{
    private readonly ActiveExecutors executors = new();

    [Fact]
    public void AStoppedExecutor_IsFoundByItsActor_AndTheOthersStay()
    {
        var (one, two) = (Guid.NewGuid(), Guid.NewGuid());
        var (first, second) = (this.Actor(), this.Actor());
        this.executors.Set(one, first);
        this.executors.Set(two, second);

        this.executors.TryRemove(first, out var stopped).Should().BeTrue();

        stopped.Should().Be(one);
        (this.executors.Count, this.executors.ActorCount).Should().Be((1, 1));
        this.executors.Contains(one).Should().BeFalse();
        this.executors.TryGet(two, out var left).Should().BeTrue();
        left.Should().Be(second);
        this.executors.TryRemove(first, out _).Should().BeFalse("it is gone already");
    }

    [Fact]
    public void TheEndOfAnEarlierExecutor_DoesNotRemoveTheNewOneOfTheSameName()
    {
        var run = Guid.NewGuid();
        var earlier = this.Actor("executor");
        this.Watch(earlier);
        this.Sys.Stop(earlier);
        this.ExpectTerminated(earlier);
        var now = this.Actor("executor");
        this.executors.Set(run, earlier);
        this.executors.Set(run, now);

        (this.executors.Count, this.executors.ActorCount).Should().Be((1, 1));
        this.executors.TryRemove(earlier, out _).Should().BeFalse();
        this.executors.TryGet(run, out var left).Should().BeTrue();
        left.Should().Be(now);
    }

    [Fact]
    public void Clear_LeavesNothing()
    {
        this.executors.Set(Guid.NewGuid(), this.Actor());

        this.executors.Clear();

        (this.executors.Count, this.executors.ActorCount).Should().Be((0, 0));
    }

    private IActorRef Actor(string? name = null) => this.Sys.ActorOf(Props.Create(() => new Idle()), name);

    private sealed class Idle : ReceiveActor
    {
    }
}
