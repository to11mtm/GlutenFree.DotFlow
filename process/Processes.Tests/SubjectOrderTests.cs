// <copyright file="SubjectOrderTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests;

using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Processes.Core;
using static Processes.Tests.Cast;

/// <summary>Several tasks about the same subject: the newest counts, or one after the other.</summary>
public sealed class SubjectOrderTests
{
    private static readonly SameSubject Newest = new(SubjectRule.NewestOnly);
    private static readonly SameSubject InOrder = new(SubjectRule.InOrder);

    [Fact]
    public void ATypeThatDoesntSay_RefusesASubject()
    {
        SubjectOrder.Arrive(new SameSubject(), true, null, []).Start.Should().Be(SubjectStart.NotSaid);
        SubjectOrder.Arrive(new SameSubject(), false, null, []).Start.Should().Be(SubjectStart.Opens);
    }

    [Fact]
    public void NewestOnly_ReplacesOpenOnes_ButNoDecision()
    {
        var open = Task();
        var decided = Task(decide: "approve");

        SubjectOrder.Arrive(Newest, true, null, [open, decided]).Should().BeEquivalentTo(new SubjectPlan(SubjectStart.Opens, [open.Id]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("approve")]
    public void NewestOnly_AnOldOneThatArrivesLate_DoesntReplaceANewerOne(string? decided)
    {
        var newer = Task(order: 7, decide: decided);
        SubjectOrder.Arrive(Newest, true, 6, [newer]).Should().BeEquivalentTo(new SubjectPlan(SubjectStart.IsReplaced, [], newer.Id));
        SubjectOrder.Arrive(Newest, true, 8, [newer]).Start.Should().Be(SubjectStart.Opens);
    }

    [Fact]
    public void InOrder_WaitsForTheDecision_AndTheLowestOrderIsNext()
    {
        var first = Task(order: 1);
        var third = Task(order: 3, open: false);
        var second = Task(order: 2, open: false, minutes: 5);

        SubjectOrder.Arrive(InOrder, true, 2, [first, third]).Should().BeEquivalentTo(new SubjectPlan(SubjectStart.Waits, [], first.Id));
        SubjectOrder.Next(InOrder, [first, third, second]).Should().BeNull();
        SubjectOrder.Next(InOrder, [Task(order: 1, decide: "approve"), third, second]).Should().Be(second.Id);
    }

    [Fact]
    public void InOrder_WithoutNumbers_TheEarliestIsNext()
    {
        var early = Task(open: false, minutes: 1);
        SubjectOrder.Next(InOrder, [Task(open: false, minutes: 2), early]).Should().Be(early.Id);
    }

    [Fact]
    public void InOrder_OneThatComesAfterALaterOneStarted_IsRefused()
    {
        var later = Task(order: 3, decide: "approve");
        SubjectOrder.Arrive(InOrder, true, 2, [later]).Should().BeEquivalentTo(new SubjectPlan(SubjectStart.TooLate, [], later.Id));
        SubjectOrder.Arrive(InOrder, true, 2, [Task(order: 3, open: false)]).Start.Should().Be(SubjectStart.Waits, "it can still go first");
    }

    [Fact]
    public void InOrder_CanWaitForTheWork_NotOnlyForTheDecision()
    {
        var rule = InOrder with { WaitForTheWork = true };
        var story = new Story(Rules(Ask(1, Anna)), subject: "db", order: 1);
        story.Answer(As(Anna), "approve");
        var next = Task(order: 2, open: false);
        var first = Guid.NewGuid();

        SubjectOrder.Next(rule, [new(first, story.Task), next]).Should().BeNull();
        story.Do(t => TaskDecisions.FinishWork(t, Start));
        story.Do(t => TaskDecisions.FinishWork(t, Start)).Should().Be(Result.Nothing);
        SubjectOrder.Next(rule, [new(first, story.Task), next]).Should().Be(next.Id);
    }

    [Fact]
    public void InOrder_ARejectedOne_HoldsNothingUp_OrStopsTheRest()
    {
        var rejected = Task(order: 1, decide: "reject");
        var next = Task(order: 2, open: false);
        SubjectOrder.Next(InOrder with { WaitForTheWork = true }, [rejected, next]).Should().Be(next.Id);
        SubjectOrder.StoppedBy(InOrder, rejected.Task, [rejected, next]).Should().BeEmpty();
        SubjectOrder.StoppedBy(InOrder with { StopAfterRejection = true }, rejected.Task, [rejected, next]).Should().Equal(next.Id);
        SubjectOrder.StoppedBy(InOrder with { StopAfterRejection = true }, Task(decide: "approve").Task, [next]).Should().BeEmpty();
    }

    [Fact]
    public void OneAtATime_RefusesASecond()
    {
        var one = new SameSubject(SubjectRule.OneAtATime);
        SubjectOrder.Arrive(one, true, null, [Task()]).Start.Should().Be(SubjectStart.Refused);
        SubjectOrder.Arrive(one, true, null, [Task(decide: "reject")]).Start.Should().Be(SubjectStart.Opens);
    }

    [Fact]
    public void AQueuedTask_CantBeAnswered_ButWithdrawn()
    {
        var story = new Story(Rules(Ask(1, Anna)), open: false);
        story.Answer(As(Anna), "approve").Refused!.Kind.Should().Be(RefusalKind.Queued);
        story.Task.NextAt.Should().BeNull("its time starts when it opens");
        story.Now = Start + TimeSpan.FromDays(9);
        story.Do(t => TaskDecisions.Open(t, story.Now));
        story.Task.DueAt.Should().Be(story.Now + TimeSpan.FromDays(2));
        story.Do(t => TaskDecisions.Withdraw(t, null, "not needed", story.Now)).Refused.Should().BeNull();
    }

    // Whatever order they arrive in, the rule holds for every one.
    [Theory]
    [InlineData(SubjectRule.InOrder)]
    [InlineData(SubjectRule.NewestOnly)]
    public void ManyArrivals_NeverBreakTheRule(SubjectRule kind)
    {
        for (var seed = 0; seed < 300; seed++)
        {
            var random = new Random(seed);
            var rule = new SameSubject(kind);
            var stories = new Dictionary<Guid, Story>();
            var opened = new List<long>();
            List<SubjectTask> All() => [.. stories.Select(s => new SubjectTask(s.Key, s.Value.Task))];
            foreach (var order in Enumerable.Range(1, 8).OrderBy(_ => random.Next()))
            {
                var plan = SubjectOrder.Arrive(rule, true, order, All());
                if (plan.Start is SubjectStart.Opens or SubjectStart.Waits)
                {
                    foreach (var old in plan.Replaces)
                    {
                        stories[old].Do(t => TaskDecisions.Replace(t, Guid.Empty, Start));
                    }

                    stories[Guid.NewGuid()] = new Story(Rules(Ask(1, Anna)), subject: "s", order: order, open: plan.Start == SubjectStart.Opens);
                    if (plan.Start == SubjectStart.Opens)
                    {
                        opened.Add(order);
                    }
                }

                All().Count(t => t.Task.Status == TaskStatus.Open).Should().BeLessThanOrEqualTo(1);
                if (random.Next(2) == 0 && stories.Values.FirstOrDefault(s => s.Task.Status == TaskStatus.Open) is { } current)
                {
                    current.Answer(As(Anna), "approve");
                    if (SubjectOrder.Next(rule, All()) is { } next)
                    {
                        stories[next].Do(t => TaskDecisions.Open(t, Start));
                        opened.Add(stories[next].Task.Order!.Value);
                    }
                }
            }

            opened.Should().BeInAscendingOrder($"seed {seed}");
        }
    }

    private static SubjectTask Task(long? order = null, bool open = true, string? decide = null, int minutes = 0)
    {
        var story = new Story(Rules(Ask(1, Anna)), subject: "s", order: order, open: open, at: Start + TimeSpan.FromMinutes(minutes));
        if (decide is not null)
        {
            story.Answer(As(Anna), decide);
        }

        return new SubjectTask(Guid.NewGuid(), story.Task);
    }
}
