// <copyright file="DistributedLockContract.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence.Locks;

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Workflow.Persistence.Abstractions;
using Xunit;

/// <summary>Contract every <see cref="IDistributedLock"/> must meet; one subclass per implementation.</summary>
public abstract class DistributedLockContract
{
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(400);

    /// <summary>Gets the lock under test, ready to use.</summary>
    protected abstract IDistributedLock Lock { get; }

    [Fact]
    public async Task Many_concurrent_acquirers_give_exactly_one_winner()
    {
        var name = Unique();
        var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(() => Lock.TryAcquireAsync(name, Long))));

        results.Count(r => r is not null).Should().Be(1);
    }

    [Fact]
    public async Task Of_many_who_want_a_lease_that_has_ended_exactly_one_gets_it()
    {
        var name = Unique();
        var lease = (await Lock.TryAcquireAsync(name, Long))!;
        for (var round = 0; round < 10; round++)
        {
            await lease.ReleaseAsync();

            var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(() => Lock.TryAcquireAsync(name, Long))));

            var next = results.Where(r => r is not null).Should().ContainSingle().Subject!;
            next.FencingToken.Should().Be(lease.FencingToken + 1);
            lease = next;
        }
    }

    [Fact]
    public async Task Held_lease_blocks_until_released_then_can_be_taken()
    {
        var name = Unique();
        var first = await Lock.TryAcquireAsync(name, Long);
        first.Should().NotBeNull();
        (await Lock.TryAcquireAsync(name, Long)).Should().BeNull();

        await first!.DisposeAsync();

        (await Lock.TryAcquireAsync(name, Long)).Should().NotBeNull();
    }

    [Fact]
    public async Task Expiry_frees_a_dead_holders_lease()
    {
        var name = Unique();
        (await Lock.TryAcquireAsync(name, Short)).Should().NotBeNull();

        var next = await PollAcquireAsync(name);

        next.Should().NotBeNull("the holder never renewed");
    }

    [Fact]
    public async Task Token_increases_across_release_and_expiry()
    {
        var name = Unique();
        var a = (await Lock.TryAcquireAsync(name, Long))!;
        await a.ReleaseAsync();
        var b = (await Lock.TryAcquireAsync(name, Short))!;
        var c = (await PollAcquireAsync(name))!;

        b.FencingToken.Should().BeGreaterThan(a.FencingToken);
        c.FencingToken.Should().BeGreaterThan(b.FencingToken);
    }

    [Fact]
    public async Task Stale_holder_cannot_renew_or_release()
    {
        var name = Unique();
        var stale = (await Lock.TryAcquireAsync(name, Short))!;
        var current = (await PollAcquireAsync(name))!;

        (await stale.RenewAsync(Long)).Should().BeFalse();
        (await stale.ReleaseAsync()).Should().BeFalse();
        (await Lock.TryAcquireAsync(name, Long)).Should().BeNull("the stale release must not free the current lease");
        (await current.RenewAsync(Long)).Should().BeTrue();
    }

    [Fact]
    public async Task Renew_extends_the_lease_past_its_original_ttl()
    {
        var name = Unique();
        var lease = (await Lock.TryAcquireAsync(name, Short))!;
        (await lease.RenewAsync(Long)).Should().BeTrue();

        await Task.Delay(Short + Short);

        (await Lock.TryAcquireAsync(name, Long)).Should().BeNull();
    }

    [Fact]
    public async Task Renew_after_expiry_fails_even_if_nobody_took_over()
    {
        var name = Unique();
        var lease = (await Lock.TryAcquireAsync(name, Short))!;
        await Task.Delay(Short + Short);

        (await lease.RenewAsync(Long)).Should().BeFalse();
    }

    [Fact]
    public async Task Different_names_do_not_interfere()
    {
        var a = await Lock.TryAcquireAsync(Unique(), Long);
        var b = await Lock.TryAcquireAsync(Unique(), Long);

        a.Should().NotBeNull();
        b.Should().NotBeNull();
    }

    private static string Unique() => "lock-" + Guid.NewGuid().ToString("N");

    private async Task<ILockLease?> PollAcquireAsync(string name)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(15))
        {
            var l = await Lock.TryAcquireAsync(name, Long);
            if (l is not null)
            {
                return l;
            }

            await Task.Delay(50);
        }

        return null;
    }
}
