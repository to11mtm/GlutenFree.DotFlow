// <copyright file="WriteQueueTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Workflow.Persistence;
using Xunit;

/// <summary>The queue that saves node records together.</summary>
public sealed class WriteQueueTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly List<int[]> saves = new();
    private readonly SemaphoreSlim started = new(0);
    private readonly SemaphoreSlim go = new(0);

    [Fact]
    public async Task What_arrives_during_a_save_is_saved_together_and_no_call_returns_before_its_save()
    {
        var queue = this.Held(new WriteQueueLimits(1));
        var first = queue.WriteAsync(1);
        await this.StartedAsync();
        var others = new[] { queue.WriteAsync(2), queue.WriteAsync(3), queue.WriteAsync(4) };

        first.IsCompleted.Should().BeFalse();
        this.go.Release();
        await first.WaitAsync(Patience);
        await this.StartedAsync();
        others.Should().OnlyContain(t => !t.IsCompleted, "their save isn't over");
        this.go.Release();
        await Task.WhenAll(others).WaitAsync(Patience);

        this.saves.Should().BeEquivalentTo(new[] { new[] { 1 }, new[] { 2, 3, 4 } }, o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task There_are_only_so_many_writers()
    {
        var queue = this.Held(new WriteQueueLimits(2));
        var writes = new List<Task>();
        for (var i = 1; i <= 2; i++)
        {
            writes.Add(queue.WriteAsync(i));
            await this.StartedAsync();
        }

        writes.AddRange(new[] { 3, 4, 5 }.Select(i => queue.WriteAsync(i)));

        (await this.started.WaitAsync(TimeSpan.FromMilliseconds(100))).Should().BeFalse("both writers are busy");
        this.go.Release(10);
        await Task.WhenAll(writes).WaitAsync(Patience);

        this.saves.SelectMany(s => s).Should().BeEquivalentTo(new[] { 1, 2, 3, 4, 5 });
    }

    [Fact]
    public async Task A_batch_has_limits_but_an_item_of_any_size_is_saved()
    {
        var queue = this.Held(new WriteQueueLimits(1, BatchCount: 3, BatchSize: 10));
        var writes = new List<Task> { queue.WriteAsync(1) };
        await this.StartedAsync();
        writes.AddRange(new[] { 1, 1, 1, 6, 4, 5, 99, 2 }.Select(i => queue.WriteAsync(i)));

        this.go.Release(20);
        await Task.WhenAll(writes).WaitAsync(Patience);

        this.saves.Should().BeEquivalentTo(
            new[] { new[] { 1 }, new[] { 1, 1, 1 }, new[] { 6, 4 }, new[] { 5 }, new[] { 99 }, new[] { 2 } }, o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task A_full_queue_makes_callers_wait_and_loses_nothing()
    {
        var queue = this.Held(new WriteQueueLimits(1, Capacity: 2));
        var writes = Enumerable.Range(1, 6).Select(i => queue.WriteAsync(i)).ToArray();
        await this.StartedAsync();
        using var impatient = new CancellationTokenSource(50);

        var noSpace = () => queue.WriteAsync(7, impatient.Token);

        await noSpace.Should().ThrowAsync<OperationCanceledException>();
        this.go.Release(20);
        await Task.WhenAll(writes).WaitAsync(Patience);
        this.saves.SelectMany(s => s).Should().BeEquivalentTo(new[] { 1, 2, 3, 4, 5, 6 });
    }

    [Fact]
    public async Task A_caller_that_gives_up_takes_nobody_along()
    {
        var queue = this.Held(new WriteQueueLimits(1));
        var first = queue.WriteAsync(1);
        await this.StartedAsync();
        using var cancel = new CancellationTokenSource();
        var given = queue.WriteAsync(2, cancel.Token);
        var kept = queue.WriteAsync(3);

        cancel.Cancel();
        this.go.Release(5);

        await given.Invoking(t => t).Should().ThrowAsync<OperationCanceledException>();
        await Task.WhenAll(first, kept).WaitAsync(Patience);
        this.saves.SelectMany(s => s).Should().Equal(1, 3);
    }

    [Fact]
    public async Task One_that_is_refused_fails_alone()
    {
        var queue = this.Held(new WriteQueueLimits(1), items => items.Contains(3) ? throw new BatchRefusedException(new InvalidOperationException("no 3")) : 0);
        var first = queue.WriteAsync(1);
        await this.StartedAsync();
        var others = new[] { 2, 3, 4 }.Select(i => queue.WriteAsync(i)).ToArray();
        this.go.Release(20);

        await others[1].Invoking(t => t).Should().ThrowAsync<BatchRefusedException>();
        await Task.WhenAll(first, others[0], others[2]).WaitAsync(Patience);
    }

    [Fact]
    public async Task After_a_failure_that_may_have_saved_something_nothing_is_saved_again()
    {
        var queue = this.Held(new WriteQueueLimits(1), items => items.Length > 1 ? throw new TimeoutException("the commit") : 0);
        var first = queue.WriteAsync(1);
        await this.StartedAsync();
        var others = new[] { 2, 3 }.Select(i => queue.WriteAsync(i)).ToArray();
        this.go.Release(20);

        await first.WaitAsync(Patience);
        foreach (var other in others)
        {
            await other.Invoking(t => t).Should().ThrowAsync<TimeoutException>();
        }

        this.saves.Should().HaveCount(2);
        await queue.WriteAsync(4).WaitAsync(Patience); // and it goes on
    }

    private async Task StartedAsync() => (await this.started.WaitAsync(Patience)).Should().BeTrue();

    // Each save waits until the test lets it go on. An item is as big as its number.
    private WriteQueue<int> Held(WriteQueueLimits limits, Func<int[], int>? then = null) => new(
        async items =>
        {
            lock (this.saves)
            {
                this.saves.Add(items.ToArray());
            }

            this.started.Release();
            await this.go.WaitAsync();
            then?.Invoke(items.ToArray());
        },
        item => item,
        limits);
}
