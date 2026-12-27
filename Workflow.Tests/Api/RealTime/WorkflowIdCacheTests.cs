// <copyright file="WorkflowIdCacheTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Api.RealTime;

using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Workflow.Api.RealTime;
using Xunit;

/// <summary>The bridge's cache lets go of runs at the same moments as when it still looked at all of them.</summary>
public sealed class WorkflowIdCacheTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    private readonly WorkflowIdCache cache = new();

    [Fact]
    public void AFinishedRun_StaysForItsGrace_AndALateEventDoesNotKeepIt()
    {
        var (run, workflow) = (Guid.NewGuid(), Guid.NewGuid());
        this.cache.Add(run, workflow, Start);
        this.cache.Finish(run, Start);

        this.cache.Finish(Guid.NewGuid(), Start.AddSeconds(29));
        this.cache.TryGet(run, Start.AddSeconds(29), out var found).Should().BeTrue();
        found.Should().Be(workflow);

        this.cache.Finish(Guid.NewGuid(), Start.AddSeconds(30));
        this.cache.TryGet(run, Start.AddSeconds(30), out _).Should().BeFalse();
        (this.cache.Count, this.cache.ListedCount).Should().Be((0, 0));
    }

    [Fact]
    public void ARunThatNeverEnds_GoesAfterAnIdleHour_CountedFromItsLastEvent()
    {
        var (quiet, busy) = (Guid.NewGuid(), Guid.NewGuid());
        this.cache.Add(busy, Guid.NewGuid(), Start);
        this.cache.Add(quiet, Guid.NewGuid(), Start);
        this.cache.TryGet(busy, Start.AddMinutes(30), out _).Should().BeTrue();

        this.cache.Finish(Guid.NewGuid(), Start.AddMinutes(60));

        this.cache.TryGet(quiet, Start.AddMinutes(60), out _).Should().BeFalse();
        this.cache.TryGet(busy, Start.AddMinutes(60), out _).Should().BeTrue();
        (this.cache.Count, this.cache.ListedCount).Should().Be((1, 1));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void WhateverHappens_ItHoldsTheSameRuns_AsAFullSearchWould(int seed)
    {
        var random = new Random(seed);
        var runs = Enumerable.Range(0, 40).Select(_ => Guid.NewGuid()).ToArray();
        var expected = new Dictionary<Guid, (DateTimeOffset ExpiresAt, bool Finished)>();
        var now = Start;
        for (var step = 0; step < 5_000; step++)
        {
            now += TimeSpan.FromSeconds(random.Next(random.Next(20) == 0 ? 1_500 : 10));
            var run = runs[random.Next(runs.Length)];
            if (random.Next(3) > 0)
            {
                if (!this.cache.TryGet(run, now, out _))
                {
                    this.cache.Add(run, run, now);
                }

                if (!expected.TryGetValue(run, out var entry) || !entry.Finished)
                {
                    expected[run] = (now + WorkflowIdCache.IdleTtl, false);
                }
            }
            else
            {
                this.cache.Finish(run, now);
                if (expected.ContainsKey(run))
                {
                    expected[run] = (now + WorkflowIdCache.FinishedGrace, true);
                }

                foreach (var gone in expected.Where(e => e.Value.ExpiresAt <= now).Select(e => e.Key).ToList())
                {
                    expected.Remove(gone);
                }
            }

            (this.cache.Count, this.cache.ListedCount).Should().Be((expected.Count, expected.Count), "step {0}", step);
        }

        runs.Where(r => this.cache.TryGet(r, now, out _)).Should().BeEquivalentTo(expected.Keys);
    }
}
