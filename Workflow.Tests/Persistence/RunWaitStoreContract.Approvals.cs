// <copyright file="RunWaitStoreContract.Approvals.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Xunit;

/// <summary>Plan 15a, T2: own references of approvals, replacing, reminders, and how an approval ended.</summary>
public abstract partial class RunWaitStoreContract
{
    [Fact]
    public async Task AReferenceBelongsToOneApproval_UntilItsRunEnds()
    {
        var type = await this.TypeAsync();
        var other = await this.TypeAsync();
        var (first, second) = (await this.RunAsync(), await this.RunAsync());
        (await this.OpenAsync(first, type, "order 1")).Stored.Should().BeTrue();
        (await this.OpenAsync(first, type, "order 1")).Stored.Should().BeTrue("a step can run twice");

        (await this.OpenAsync(second, type, "order 1")).Should().Be(new ApprovalClaim(false, new ApprovalHolder(first, Node)));
        (await this.OpenAsync(second, type, "Order 1")).Stored.Should().BeTrue("they are compared exactly");
        (await this.OpenAsync(second, other, "order 1")).Stored.Should().BeTrue("another type is another matter");
        (await this.Waits.FindApprovalAsync(type, "order 1")).Should().Be(new ApprovalHolder(first, Node));
        (await this.Waits.FindApprovalAsync(type, "Order 1")).Should().BeNull("the second run has given it up");
        await this.Waits.SignalAsync(first, Node, Yes, Admin, Now, approved: true);
        (await this.OpenAsync(second, type, "order 1")).Stored.Should().BeFalse("a repeated answer must not be taken for the second run");

        await this.History.EndExecutionAsync(first, ExecutionState.Completed, Now);

        (await this.OpenAsync(second, type, "order 1")).Stored.Should().BeTrue();
        await this.History.EndExecutionAsync(second, ExecutionState.Completed, Now);
        (await this.OpenAsync(second, type, "order 1")).Should().Be(new ApprovalClaim(false));
        (await this.Waits.FindApprovalAsync(type, "order 1")).Should().BeNull();
    }

    [Fact]
    public async Task ManyRunsWantOneReference_OneGetsIt()
    {
        var type = await this.TypeAsync();
        var runs = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => this.RunAsync()));
        for (var round = 0; round < 8; round++)
        {
            var reference = "round " + round;
            var claims = await Task.WhenAll(runs.Select(run => Task.Run(() => this.Waits.OpenApprovalAsync(run, "n" + round, new NewApproval(type, Yes, reference)))));
            claims.Count(c => c.Stored).Should().Be(1);
            var winner = new ApprovalHolder(runs[Array.FindIndex(claims, c => c.Stored)], "n" + round);
            claims.Where(c => !c.Stored).Should().OnlyContain(c => c.Holder == winner);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReplacedApproval_IsOver_AndItsRunIsFoundIfItIsParked(bool parked)
    {
        var type = await this.TypeAsync();
        var (old, next) = (await this.RunAsync(), await this.RunAsync());
        await this.OpenAsync(old, type, "order 1");
        await this.Waits.SettleAsync(old, A, Node, timeOut: false, Now, new WaitStart(Now, Now.AddDays(1), type));
        if (parked)
        {
            (await this.ParkAsync(old, Now.AddDays(1))).Should().Be(ParkResult.Parked);
        }

        (await this.Waits.ReplaceApprovalAsync(new ApprovalHolder(old, Node), type, "order 2", next, Now)).Should().BeFalse("it hasn't this one");
        (await this.OpenAsync(old)).Should().NotBeNull();
        (await this.Waits.ReplaceApprovalAsync(new ApprovalHolder(old, Node), type, "order 1", next, Now)).Should().BeTrue();
        (await this.Waits.ReplaceApprovalAsync(new ApprovalHolder(old, Node), type, "order 1", next, Now)).Should().BeFalse("it is done");

        (await this.OpenAsync(next, type, "order 1")).Stored.Should().BeTrue();
        (await this.OpenAsync(old)).Should().BeNull();
        (await this.Waits.SignalAsync(old, Node, Yes, Admin, Now, approved: true)).Should().Be(SignalResult.Replaced);
        (await this.History.GetExecutionAsync(old))!.Decision.Should().Be(ApprovalDecisions.Replaced);
        (await this.Waits.FindDueAsync(Now, 1000)).Contains(old).Should().Be(parked);
        if (parked)
        {
            (await this.Waits.TryWakeAsync(old, A)).Should().BeTrue();
        }

        var outcome = await this.Waits.SettleAsync(old, A, Node, timeOut: false, Now);
        (outcome!.State, outcome.ReplacedBy, outcome.At).Should().Be((WaitState.Replaced, next, Now));
    }

    [Fact]
    public async Task AnAnsweredApproval_GivesItsReferenceAway_AndKeepsItsAnswer()
    {
        var type = await this.TypeAsync();
        var (old, next) = (await this.RunAsync(), await this.RunAsync());
        await this.OpenAsync(old, type, "order 1");
        await this.Waits.SignalAsync(old, Node, Yes, Admin, Now, approved: false);

        (await this.Waits.ReplaceApprovalAsync(new ApprovalHolder(old, Node), type, "order 1", next, Now)).Should().BeFalse("nothing ended by it");

        (await this.OpenAsync(next, type, "order 1")).Stored.Should().BeTrue();
        (await this.Waits.SettleAsync(old, A, Node, timeOut: false, Now))!.Payload.Should().Equal(Yes);
        (await this.History.GetExecutionAsync(old))!.Decision.Should().Be(ApprovalDecisions.Rejected);
    }

    // Two that replace each other lock two runs and a type. Nobody may wait for ever.
    [Fact]
    public async Task RunsThatReplaceEachOther_WhileOthersAnswer_DoNotBlockEachOther()
    {
        var type = await this.TypeAsync();
        var runs = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => this.RunAsync()));
        async Task TakeAsync(Guid run, int round)
        {
            for (var i = 0; i < 50; i++)
            {
                var claim = await this.Waits.OpenApprovalAsync(run, "n" + round, new NewApproval(type, Yes, "x" + round));
                if (claim.Stored)
                {
                    return;
                }

                await this.Waits.ReplaceApprovalAsync(claim.Holder!, type, "x" + round, run, Now);
            }

            throw new TimeoutException("It never got the reference.");
        }

        for (var round = 0; round < 10; round++)
        {
            var n = round;
            var work = runs.Select(run => Task.Run(() => TakeAsync(run, n)))
                .Concat(runs.Select(run => Task.Run(() => (Task)this.Waits.SignalAsync(run, "n" + n, Yes, Admin, Now, approved: true))));
            await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task HowAnApprovalEnded_IsKeptWithItsRun_ButNotForAPlainWait()
    {
        var type = await this.TypeAsync();
        var (approval, late, plain) = (await this.RunAsync(), await this.RunAsync(), await this.WaitAsync(type));
        await this.OpenAsync(approval, type, null);
        await this.OpenAsync(late, type, null);
        (await this.History.GetExecutionAsync(approval))!.Decision.Should().BeNull();

        await this.Waits.SignalAsync(approval, Node, Yes, Admin, Now, approved: true);
        await this.Waits.SignalAsync(approval, Node, No, Admin, Now, approved: false);
        await this.Waits.SettleAsync(late, A, Node, timeOut: true, Now);
        await this.Waits.SignalAsync(plain, Node, Yes, Admin, Now, approved: true);

        (await this.History.GetExecutionAsync(approval))!.Decision.Should().Be(ApprovalDecisions.Approved, "the first answer counts");
        (await this.History.GetExecutionAsync(late))!.Decision.Should().Be(ApprovalDecisions.TimedOut);
        (await this.History.GetExecutionAsync(plain))!.Decision.Should().BeNull();
        await this.History.EndExecutionAsync(approval, ExecutionState.Completed, Now);
        (await this.History.GetExecutionAsync(approval))!.Decision.Should().Be(ApprovalDecisions.Approved, "it stays when the wait is gone");
    }

    [Fact]
    public async Task AReminder_IsTakenOnce_AndAgainAfterTheLease_UntilItIsDone()
    {
        var type = await this.TypeAsync();
        var (run, answered) = (await this.RunAsync(), await this.RunAsync());
        foreach (var each in new[] { run, answered })
        {
            await this.OpenAsync(each, type, null);
            await this.Waits.SetReminderAsync(each, Node, Now.AddHours(1), new byte[] { 0, 7 });
        }

        await this.Waits.SignalAsync(answered, Node, Yes, Admin, Now, approved: true);
        async Task<Reminder?> TakeAsync(TimeSpan after)
            => (await this.Waits.TakeRemindersAsync(Now + after, TimeSpan.FromMinutes(5), 1000)).SingleOrDefault(r => r.ExecutionId == run || r.ExecutionId == answered);

        (await TakeAsync(TimeSpan.FromMinutes(59))).Should().BeNull();
        var takers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => TakeAsync(TimeSpan.FromHours(1)))));
        var mine = takers.Where(t => t is not null).Should().ContainSingle().Subject!;
        (mine.ExecutionId, mine.NodeId).Should().Be((run, Node));
        mine.Request.Should().Equal(0, 7);
        (await TakeAsync(TimeSpan.FromMinutes(64))).Should().BeNull();
        (await TakeAsync(TimeSpan.FromMinutes(66))).Should().NotBeNull("whoever had it may have died");
        await this.Waits.EndReminderAsync(run, Node);
        (await TakeAsync(TimeSpan.FromDays(1))).Should().BeNull();
    }

    [Fact]
    public async Task ApprovalsAreListedByReference()
    {
        var type = await this.TypeAsync();
        var run = await this.RunAsync();
        await this.OpenAsync(run, type, "order 1");
        await this.Waits.SettleAsync(run, A, Node, timeOut: false, Now, new WaitStart(Now, null, type));

        (await this.Waits.ListAsync(new WaitFilter(Type: type, Reference: "order 1"), new Pagination(1, 10))).Items.Single().Reference.Should().Be("order 1");
        (await this.Waits.ListAsync(new WaitFilter(Type: type, Reference: "order 2"), new Pagination(1, 10))).Items.Should().BeEmpty();
    }

    [Fact]
    public async Task WhetherATypeReplaces_IsKept_AndIsARule()
    {
        var type = await this.TypeAsync();
        var before = (await this.Types.GetAsync(type))!;
        before.Replaces.Should().BeFalse();

        await this.Types.SaveAsync(before with { Replaces = true });

        (await this.Types.GetAsync(type))!.Replaces.Should().BeTrue();
        (await this.Types.ListAsync()).Single(t => t.Id == type).Replaces.Should().BeTrue();
        before.HasSameRulesAs(before with { Replaces = true }).Should().BeFalse("open approvals are affected");
        var added = before with { Id = type + "-2", Replaces = true };
        await this.Types.SaveAsync(added);
        (await this.Types.GetAsync(added.Id))!.Replaces.Should().BeTrue();
    }

    private Task<ApprovalClaim> OpenAsync(Guid run, string type, string? reference) => this.Waits.OpenApprovalAsync(run, Node, new NewApproval(type, new byte[] { 1 }, reference));
}
