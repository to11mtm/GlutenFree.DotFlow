// <copyright file="ReadQueueTests.cs" company="GlutenFree">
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

/// <summary>The queue that reads several keys with one query.</summary>
public sealed class ReadQueueTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly List<int[]> reads = new();
    private readonly SemaphoreSlim started = new(0);
    private readonly SemaphoreSlim go = new(0);
    private string saved = "old";

    [Fact]
    public async Task What_is_asked_during_a_read_is_read_together_and_each_gets_its_own()
    {
        var queue = this.Held(readers: 1);
        var first = queue.ReadAsync(1);
        await this.StartedAsync();
        var others = new[] { 2, 3, 2, 4, 3 }.Select(k => queue.ReadAsync(k)).ToArray();
        this.go.Release(10);

        (await first.WaitAsync(Patience)).Should().Be("1 old");
        (await Task.WhenAll(others).WaitAsync(Patience)).Should().Equal("2 old", "3 old", "2 old", "4 old", "3 old");
        this.reads.Should().BeEquivalentTo(new[] { new[] { 1 }, new[] { 2, 3, 4 } }, o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task Who_asks_after_a_query_started_gets_a_later_one()
    {
        var queue = this.Held(readers: 1);
        var before = queue.ReadAsync(1);
        await this.StartedAsync();

        this.saved = "new"; // the first query has read the old value already
        var after = queue.ReadAsync(1);
        this.go.Release(10);

        (await before.WaitAsync(Patience)).Should().Be("1 old");
        (await after.WaitAsync(Patience)).Should().Be("1 new");
    }

    [Fact]
    public async Task A_key_without_a_row_has_an_answer_too()
    {
        var queue = this.Held(readers: 1);
        var first = queue.ReadAsync(-1);
        await this.StartedAsync();
        var others = new[] { 2, -3, 4 }.Select(k => queue.ReadAsync(k)).ToArray();
        this.go.Release(10);

        (await first.WaitAsync(Patience)).Should().Be("nothing");
        (await Task.WhenAll(others).WaitAsync(Patience)).Should().Equal("2 old", "nothing", "4 old");
    }

    [Fact]
    public async Task A_row_that_cannot_be_read_fails_only_those_who_asked_for_it()
    {
        var queue = this.Held(readers: 1);
        var first = queue.ReadAsync(1);
        await this.StartedAsync();
        var others = new[] { 2, 13, 13, 4 }.Select(k => queue.ReadAsync(k)).ToArray();
        this.go.Release(10);

        await others[1].Invoking(t => t).Should().ThrowAsync<FormatException>();
        await others[2].Invoking(t => t).Should().ThrowAsync<FormatException>();
        (await Task.WhenAll(first, others[0], others[3]).WaitAsync(Patience)).Should().Equal("1 old", "2 old", "4 old");
    }

    [Fact]
    public async Task A_query_that_fails_fails_its_calls_and_the_next_one_works()
    {
        var queue = this.Held(readers: 1);
        var first = queue.ReadAsync(1);
        await this.StartedAsync();
        var others = new[] { 2, 666 }.Select(k => queue.ReadAsync(k)).ToArray();
        this.go.Release(10);

        await first.WaitAsync(Patience);
        foreach (var other in others)
        {
            await other.Invoking(t => t).Should().ThrowAsync<TimeoutException>();
        }

        (await queue.ReadAsync(2).WaitAsync(Patience)).Should().Be("2 old");
    }

    [Fact]
    public async Task There_are_only_so_many_readers_and_keys_in_a_query()
    {
        var queue = this.Held(readers: 2, keys: 3);
        var calls = new List<Task<string>>();
        for (var i = 1; i <= 2; i++)
        {
            calls.Add(queue.ReadAsync(i));
            await this.StartedAsync();
        }

        calls.AddRange(Enumerable.Range(3, 7).Select(k => queue.ReadAsync(k)));
        (await this.started.WaitAsync(TimeSpan.FromMilliseconds(100))).Should().BeFalse("both readers are busy");
        this.go.Release(10);

        (await Task.WhenAll(calls).WaitAsync(Patience)).Should().Equal(Enumerable.Range(1, 9).Select(k => $"{k} old"));
        this.reads.Should().OnlyContain(r => r.Length <= 3).And.HaveCount(5);
    }

    [Fact]
    public async Task A_caller_that_gives_up_takes_nobody_along()
    {
        var queue = this.Held(readers: 1);
        var first = queue.ReadAsync(1);
        await this.StartedAsync();
        using var cancel = new CancellationTokenSource();
        var given = queue.ReadAsync(2, cancel.Token);
        var kept = queue.ReadAsync(2);

        cancel.Cancel();
        await given.Invoking(t => t).Should().ThrowAsync<OperationCanceledException>();
        await queue.Invoking(q => q.ReadAsync(3, cancel.Token)).Should().ThrowAsync<OperationCanceledException>();
        this.go.Release(10);

        (await Task.WhenAll(first, kept).WaitAsync(Patience)).Should().Equal("1 old", "2 old");
        this.reads.SelectMany(r => r).Should().Equal(1, 2);
    }

    private async Task StartedAsync() => (await this.started.WaitAsync(Patience)).Should().BeTrue();

    // Each query reads at its start, and then waits until the test lets it go on. Negative keys have no row, 13 can't be read, 666 breaks the query.
    private ReadQueue<int, string, string> Held(int readers, int keys = 25) => new(
        async asked =>
        {
            var value = this.saved;
            lock (this.reads)
            {
                this.reads.Add(asked.ToArray());
            }

            this.started.Release();
            await this.go.WaitAsync();
            return asked.Contains(666) ? throw new TimeoutException() : asked.Where(k => k > 0).ToDictionary(k => k, k => $"{k} {value}");
        },
        row => row is null ? "nothing" : row.StartsWith("13", StringComparison.Ordinal) ? throw new FormatException() : row,
        readers,
        keys);
}
