// <copyright file="SingleNodeRunCleanupTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Api;

using System;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.TestKit.Xunit2;
using FluentAssertions;
using LanguageExt;
using Microsoft.Extensions.Logging.Abstractions;
using Workflow.Api.Execution;
using Workflow.Api.Webhooks;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Tests.Persistence;
using Xunit;

/// <summary>Plan 13, G3: without clustering, the runs of a process that is gone get an end.</summary>
public sealed class SingleNodeRunCleanupTests : TestKit
{
    private readonly InMemoryExecutionHistory history = new();
    private readonly InProcessDistributedLock locks = new();
    private readonly Guid ours = Guid.NewGuid();

    [Fact]
    public async Task RunsOfAnEarlierProcess_AreFailed_AndRunsOfThisOneAreNot()
    {
        var left = this.Running();
        this.history[this.ours] = Run(this.ours, ExecutionState.Running, TimeSpan.FromHours(1));
        var recent = Guid.NewGuid();
        this.history[recent] = Run(recent, ExecutionState.Pending, TimeSpan.Zero);
        var forgotten = Guid.NewGuid();
        this.history[forgotten] = Run(forgotten, ExecutionState.Pending, TimeSpan.FromMinutes(6));

        using var service = this.Service();
        await service.StartAsync(CancellationToken.None);

        await this.EventuallyAsync(() => this.history[left]!.State == ExecutionState.Failed && this.history[forgotten]!.State == ExecutionState.Failed);
        this.history[left]!.Error.Should().Be(LeftBehindRuns.ProcessStopped);
        this.history[left]!.CompletedAt.Should().NotBeNull();
        this.history[forgotten]!.Error.Should().Be(LeftBehindRuns.NeverStarted);
        this.history[this.ours]!.State.Should().Be(ExecutionState.Running);
        this.history[recent]!.State.Should().Be(ExecutionState.Pending);
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task WhileAnotherProcessHoldsTheLock_NothingIsTouched()
    {
        var left = this.Running();
        var other = (await this.locks.TryAcquireAsync(SingleNodeRunCleanupService.LockName, TimeSpan.FromMinutes(5)))!;
        using var service = this.Service();
        await service.StartAsync(CancellationToken.None);

        await Task.Delay(TimeSpan.FromSeconds(2.5));
        this.history[left]!.State.Should().Be(ExecutionState.Running);

        // The other process stops, or its lease runs out after a crash.
        await other.ReleaseAsync();
        await this.EventuallyAsync(() => this.history[left]!.State == ExecutionState.Failed);
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task TheLock_IsKeptWhileTheServiceRuns_AndGivenBackWhenItStops()
    {
        using var service = this.Service();
        await service.StartAsync(CancellationToken.None);
        await this.EventuallyAsync(async () => await this.locks.TryAcquireAsync(SingleNodeRunCleanupService.LockName, TimeSpan.FromMilliseconds(1)) is null);

        await Task.Delay(TimeSpan.FromSeconds(4)); // longer than the lease
        (await this.locks.TryAcquireAsync(SingleNodeRunCleanupService.LockName, TimeSpan.FromSeconds(1))).Should().BeNull();

        await service.StopAsync(CancellationToken.None);
        (await this.locks.TryAcquireAsync(SingleNodeRunCleanupService.LockName, TimeSpan.FromSeconds(1))).Should().NotBeNull();
    }

    private static ExecutionRecord Run(Guid id, ExecutionState state, TimeSpan age) => new(id, Guid.NewGuid(), state, DateTimeOffset.UtcNow - age);

    private Guid Running()
    {
        var id = Guid.NewGuid();
        this.history[id] = Run(id, ExecutionState.Running, TimeSpan.FromMinutes(1));
        return id;
    }

    private SingleNodeRunCleanupService Service() => new(
        () => this.history,
        this.locks,
        new WorkflowSupervisorActorRef(this.Sys.ActorOf(Props.Create(() => new FakeSupervisor(this.ours)))),
        new RunCleanupOptions { HostLeaseSeconds = 3 },
        NullLogger<SingleNodeRunCleanupService>.Instance);

    private Task EventuallyAsync(Func<bool> condition) => this.EventuallyAsync(() => Task.FromResult(condition()));

    private Task EventuallyAsync(Func<Task<bool>> condition) => this.AwaitConditionAsync(condition, TimeSpan.FromSeconds(15));

    private sealed class FakeSupervisor : ReceiveActor
    {
        public FakeSupervisor(Guid running)
        {
            this.Receive<GetWorkflowStatus>(m => this.Sender.Tell(m.ExecutionId == running
                ? new WorkflowStatusResponse(m.ExecutionId, ExecutionState.Running, 0, HashMap<string, NodeExecutionState>.Empty, DateTimeOffset.UtcNow, Option<DateTimeOffset>.None, Option<string>.None)
                : new Status.Failure(new InvalidOperationException($"Execution {m.ExecutionId} not found"))));
        }
    }
}
