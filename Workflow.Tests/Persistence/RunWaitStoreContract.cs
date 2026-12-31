// <copyright file="RunWaitStoreContract.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LanguageExt;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Xunit;

/// <summary>Plan 14, W2: what every store of waits must do.</summary>
public abstract partial class RunWaitStoreContract
{
    private const string A = "127.0.0.1:1#1";
    private const string B = "127.0.0.1:2#2";
    private const string Node = "approval";

    private static readonly byte[] Yes = { 1 };
    private static readonly byte[] No = { 2 };
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);

    protected abstract IPersistenceProvider Provider { get; }

    private IRunWaitStore Waits => this.Provider.RunWaits!;

    private IExecutionHistoryRepository History => this.Provider.ExecutionHistory;

    private IExecutionOwnershipStore Ownership => this.Provider.ExecutionOwnership!;

    [Fact]
    public async Task AParkedRun_SaysSoEverywhere_AndRecoveryDoesNotSeeIt()
    {
        var run = await this.RunAsync();

        (await this.ParkAsync(run, Now.AddDays(2), sequence: 7)).Should().Be(ParkResult.Parked);

        (await this.History.GetExecutionAsync(run))!.State.Should().Be(ExecutionState.Waiting);
        var row = (await this.Ownership.GetAsync(run))!;
        (row.Owner, row.Sequence).Should().Be((IRunWaitStore.ParkedOwner, 7));
        row.Checkpoint.Should().Equal(9, 9);
        (await this.Ownership.ListAsync()).Should().NotContain(r => r.ExecutionId == run);
        (await this.ParkAsync(run, Now.AddDays(2), sequence: 7)).Should().Be(ParkResult.Parked, "the first answer may have been lost");
    }

    [Fact]
    public async Task WhatAParkedRunWaitsFor_CanBeListed()
    {
        var run = await this.RunAsync();
        (await this.Waits.ListOpenAsync(run)).Should().BeEmpty("it isn't parked");
        var waits = new Dictionary<string, DateTimeOffset?> { ["never"] = null, ["late"] = Now.AddDays(3), ["soon"] = Now.AddDays(1) };
        await this.Waits.TryParkAsync(new ParkedRun(run, A, 1, new byte[] { 9 }, waits, Now));

        (await this.Waits.ListOpenAsync(run)).Should().Equal(
            new RunWait("soon", Now, Now.AddDays(1)), new RunWait("late", Now, Now.AddDays(3)), new RunWait("never", Now, null));

        await this.Waits.SignalAsync(run, "late", Yes, Answerer.ByAddress, Now);
        (await this.Waits.ListOpenAsync(run)).Select(w => w.NodeId).Should().Equal("soon", "never");
        await this.Waits.TryWakeAsync(run, B);
        (await this.Waits.ListOpenAsync(run)).Should().BeEmpty("it runs again");
        (await this.Waits.ListOpenAsync(Guid.NewGuid())).Should().BeEmpty();
    }

    [Fact]
    public async Task OnlyTheOwnerOfARunningRun_CanParkIt()
    {
        var run = await this.RunAsync();
        (await this.ParkAsync(run, null, owner: B)).Should().Be(ParkResult.NotOwned);
        (await this.ParkAsync(run, null, sequence: 0)).Should().Be(ParkResult.NotOwned, "the stored checkpoint is not older");
        await this.History.EndExecutionAsync(run, ExecutionState.Cancelled, Now);
        (await this.ParkAsync(run, null)).Should().Be(ParkResult.NotOwned, "it was cancelled meanwhile");

        (await this.History.GetExecutionAsync(run))!.State.Should().Be(ExecutionState.Cancelled);
        (await this.Ownership.GetAsync(run))!.Owner.Should().Be(A);
        (await this.ParkAsync(Guid.NewGuid(), null)).Should().Be(ParkResult.NotOwned);
    }

    [Fact]
    public async Task AnAnswerBeforeTheWait_IsKept_AndTheRunIsNotParked()
    {
        var run = await this.RunAsync();
        (await this.Waits.SignalAsync(run, Node, Yes, Answerer.ByAddress, Now)).Should().Be(SignalResult.Stored);

        (await this.ParkAsync(run, Now.AddDays(2))).Should().Be(ParkResult.WaitOver);

        (await this.Ownership.GetAsync(run))!.Owner.Should().Be(A);
        (await this.Ownership.GetAsync(run))!.Checkpoint.Should().BeNull("nothing of the attempt stays");
        (await this.History.GetExecutionAsync(run))!.State.Should().Be(ExecutionState.Running);
        (await this.OutcomeAsync(run)).Should().Be((WaitState.Answered, Now, 1));
    }

    [Fact]
    public async Task TheFirstAnswerStays()
    {
        var run = await this.RunAsync();
        await this.ParkAsync(run, null);

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => Task.Run(() => this.Waits.SignalAsync(run, Node, i == 0 ? Yes : No, Answerer.ByAddress, Now.AddSeconds(i)))));

        results.Count(r => r == SignalResult.StoredForParked).Should().Be(1);
        results.Count(r => r == SignalResult.AlreadyAnswered).Should().Be(9);
        var first = Array.IndexOf(results, SignalResult.StoredForParked);
        (await this.Waits.TryWakeAsync(run, B)).Should().BeTrue();
        (await this.Waits.SettleAsync(run, B, Node, timeOut: false, Now))!.Since.Should().Be(Now, "that is when it was parked");
        (await this.OutcomeAsync(run, B)).Should().Be((WaitState.Answered, Now.AddSeconds(first), first == 0 ? 1 : 2));
    }

    [Fact]
    public async Task AnAnswerAndAParkAtTheSameMoment_NeverMissEachOther()
    {
        for (var round = 0; round < 100; round++)
        {
            var run = await this.RunAsync();
            var park = Task.Run(() => this.ParkAsync(run, null));
            var signal = Task.Run(() => this.Waits.SignalAsync(run, Node, Yes, Answerer.ByAddress, Now));

            var (parked, signalled) = (await park, await signal);

            // Either the executor goes on and finds the answer, or the run is parked and due.
            (parked, signalled).Should().BeOneOf((ParkResult.WaitOver, SignalResult.Stored), (ParkResult.Parked, SignalResult.StoredForParked));
            if (parked == ParkResult.Parked)
            {
                (await this.Waits.FindDueAsync(Now, 1000)).Should().Contain(run);
            }
            else
            {
                (await this.OutcomeAsync(run)).State.Should().Be(WaitState.Answered);
            }

            await this.History.EndExecutionAsync(run, ExecutionState.Completed, Now);
        }
    }

    [Fact]
    public async Task OfManyServers_OneContinuesTheRun()
    {
        var run = await this.RunAsync();
        await this.ParkAsync(run, null);

        var woken = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => this.Waits.TryWakeAsync(run, $"node{i}"))));

        woken.Count(w => w).Should().Be(1);
        (await this.Ownership.GetAsync(run))!.Owner.Should().Be($"node{Array.IndexOf(woken, true)}");
        (await this.Ownership.GetAsync(run))!.Checkpoint.Should().Equal(9, 9);
        (await this.History.GetExecutionAsync(run))!.State.Should().Be(ExecutionState.Running);
        (await this.Waits.TryWakeAsync(await this.RunAsync(), B)).Should().BeFalse("that one isn't parked");
    }

    [Fact]
    public async Task ARunThatWasWokenInVain_CanBePutBack_ByWhoHasIt()
    {
        var run = await this.RunAsync();
        (await this.Waits.TryReturnAsync(run, A)).Should().BeFalse("it was never parked, so there is nothing to go on from");
        await this.ParkAsync(run, Now);
        (await this.Waits.TryReturnAsync(run, A)).Should().BeFalse("nobody has it");
        await this.Waits.TryWakeAsync(run, B);
        (await this.Waits.TryReturnAsync(run, A)).Should().BeFalse("somebody else has it");

        (await this.Waits.TryReturnAsync(run, B)).Should().BeTrue();

        (await this.History.GetExecutionAsync(run))!.State.Should().Be(ExecutionState.Waiting);
        (await this.Waits.FindDueAsync(Now, 1000)).Should().Contain(run);
        (await this.Waits.TryWakeAsync(run, A)).Should().BeTrue();
        (await this.Ownership.GetAsync(run))!.Checkpoint.Should().Equal(9, 9);
    }

    // Whether a run whose server died can go on, or could repeat a step, depends on this mark alone.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATakenRun_IsJustTaken_UntilItsOwnerLearnsThatTheWaitIsOver(bool answered)
    {
        async Task<bool> JustTaken(Guid id) => (await this.Ownership.GetAsync(id))!.JustTaken;
        var run = await this.RunAsync();
        (await JustTaken(run)).Should().BeFalse("it was started, not taken");
        await this.ParkAsync(run, Now);
        (await JustTaken(run)).Should().BeFalse("nobody has it");
        if (answered)
        {
            await this.Waits.SignalAsync(run, Node, Yes, Answerer.ByAddress, Now);
        }

        await this.Waits.TryWakeAsync(run, B);
        (await JustTaken(run)).Should().BeTrue();
        (await this.Ownership.ListAsync()).Single(r => r.ExecutionId == run).JustTaken.Should().BeTrue();
        await this.Ownership.TryClaimAsync(run, B, A);
        (await JustTaken(run)).Should().BeTrue("whoever takes it over has to know");
        await this.Waits.SettleAsync(run, A, "elsewhere", timeOut: false, Now);
        await this.Waits.SettleAsync(run, B, Node, timeOut: true, Now);
        (await JustTaken(run)).Should().BeTrue("one wait is open, and B doesn't have the run");

        (await this.Waits.SettleAsync(run, A, Node, timeOut: !answered, Now))!.State.Should().Be(answered ? WaitState.Answered : WaitState.TimedOut);

        (await JustTaken(run)).Should().BeFalse("its next step can start");
        (await this.Waits.TryReturnAsync(run, A)).Should().BeFalse("that step could run twice");
        (await this.History.GetExecutionAsync(run))!.State.Should().Be(ExecutionState.Running);
    }

    [Fact]
    public async Task ARunThatWaitsAgain_IsNotJustTaken()
    {
        var run = await this.RunAsync();
        await this.ParkAsync(run, Now);
        await this.Waits.TryWakeAsync(run, A);
        (await this.ParkAsync(run, Now, sequence: 2)).Should().Be(ParkResult.Parked);
        (await this.Ownership.GetAsync(run))!.JustTaken.Should().BeFalse();
        await this.Waits.TryWakeAsync(run, A);
        await this.Waits.TryReturnAsync(run, A);
        (await this.Ownership.GetAsync(run))!.JustTaken.Should().BeFalse("a server of an older version may take it next, and wouldn't remove the mark");
    }

    [Fact]
    public async Task AWaitEndsInOneWay_ByItsAnswerOrItsDeadline()
    {
        for (var round = 0; round < 30; round++)
        {
            var run = await this.RunAsync();
            var timeOut = Task.Run(() => this.Waits.SettleAsync(run, A, Node, timeOut: true, Now));
            var signal = Task.Run(() => this.Waits.SignalAsync(run, Node, Yes, Answerer.ByAddress, Now));

            var (outcome, signalled) = ((await timeOut)!, await signal);

            (outcome.State, signalled).Should().BeOneOf((WaitState.TimedOut, SignalResult.TimedOut), (WaitState.Answered, SignalResult.Stored));
            (await this.OutcomeAsync(run)).State.Should().Be(outcome.State, "asking again, after a crash, gives the same");
            (await this.ParkAsync(run, Now)).Should().Be(ParkResult.WaitOver);
        }
    }

    [Fact]
    public async Task AnOpenWaitStaysOpen_AndOnlyTheOwnerSettlesIt()
    {
        var run = await this.RunAsync();

        (await this.OutcomeAsync(run)).State.Should().Be(WaitState.Open);
        (await this.Waits.SettleAsync(run, B, Node, timeOut: true, Now)).Should().BeNull();
        (await this.Waits.SignalAsync(run, Node, Yes, Answerer.ByAddress, Now)).Should().Be(SignalResult.Stored, "the other node didn't end the wait");
    }

    [Fact]
    public async Task ParkedRunsAreDue_AfterAnAnswerOrTheirDeadline_TheLongestOverdueFirst()
    {
        var (late, later, answered, never, notYet) = (await this.RunAsync(), await this.RunAsync(), await this.RunAsync(), await this.RunAsync(), await this.RunAsync());
        await this.ParkAsync(later, Now.AddMinutes(20));
        await this.ParkAsync(late, Now.AddMinutes(10));
        await this.ParkAsync(answered, Now.AddDays(9));
        await this.ParkAsync(never, null);
        await this.ParkAsync(notYet, Now.AddMinutes(31));
        await this.Waits.SignalAsync(answered, Node, Yes, Answerer.ByAddress, Now.AddMinutes(15));
        var mine = new[] { late, later, answered, never, notYet };

        (await this.Waits.FindDueAsync(Now.AddMinutes(30), 1000)).Where(mine.Contains).Should().Equal(late, answered, later);
        (await this.Waits.FindDueAsync(Now.AddMinutes(30), 1)).Should().HaveCount(1);
        await this.Waits.TryWakeAsync(late, A);
        (await this.Waits.FindDueAsync(Now.AddMinutes(30), 1000)).Should().NotContain(late, "it is running");
    }

    [Fact]
    public async Task AWaitThatIsOver_DoesNotWakeTheRun_WhenItWaitsSomewhereElse()
    {
        var run = await this.RunAsync();
        await this.ParkAsync(run, Now);
        await this.Waits.SignalAsync(run, Node, Yes, Answerer.ByAddress, Now);
        await this.Waits.TryWakeAsync(run, A);

        (await this.ParkAsync(run, Now.AddDays(1), sequence: 9, node: "second")).Should().Be(ParkResult.Parked);

        (await this.Waits.FindDueAsync(Now.AddHours(1), 1000)).Should().NotContain(run, "it would be woken again and again");
        (await this.Waits.SignalAsync(run, Node, No, Answerer.ByAddress, Now)).Should().Be(SignalResult.AlreadyAnswered);
        (await this.Waits.FindDueAsync(Now.AddDays(1), 1000)).Should().Contain(run);
    }

    [Fact]
    public async Task WaitingAgainAtTheSameNode_KeepsWhenItBegan_AndTakesTheNewDeadline()
    {
        var run = await this.RunAsync();
        await this.ParkAsync(run, Now.AddMinutes(10));
        await this.Waits.TryWakeAsync(run, A);

        // The same moments in other time zones: only the moment may count.
        var deadline = Now.AddMinutes(20).ToOffset(TimeSpan.FromHours(2));
        (await this.Waits.TryParkAsync(new ParkedRun(
            run, A, 2, Yes, new Dictionary<string, DateTimeOffset?> { [Node] = deadline }, Now.AddMinutes(5)))).Should().Be(ParkResult.Parked);

        (await this.Waits.FindDueAsync(Now.AddMinutes(19).ToOffset(TimeSpan.FromHours(5)), 1000)).Should().NotContain(run);
        (await this.Waits.FindDueAsync(Now.AddMinutes(20).ToOffset(TimeSpan.FromHours(-5)), 1000)).Should().Contain(run);
        await this.Waits.TryWakeAsync(run, A);
        (await this.Waits.SettleAsync(run, A, Node, timeOut: false, Now))!.Since.Should().Be(Now);
    }

    [Fact]
    public async Task EndingAParkedRun_LeavesNothingBehind_AndRefusesAnswers()
    {
        var run = await this.RunAsync();
        await this.ParkAsync(run, Now);
        (await this.History.EndExecutionAsync(run, ExecutionState.Cancelled, Now, onlyFrom: ExecutionState.Waiting)).Should().Be(EndExecutionResult.Ended);

        (await this.Ownership.GetAsync(run)).Should().BeNull("no executor is there to remove it");
        (await this.Waits.FindDueAsync(Now, 1000)).Should().NotContain(run);
        (await this.Waits.SignalAsync(run, Node, Yes, Answerer.ByAddress, Now)).Should().Be(SignalResult.RunOver);
        (await this.Waits.TryWakeAsync(run, A)).Should().BeFalse();
        (await this.CountWaitsAsync(run)).Should().Be(0);
        (await this.Waits.SignalAsync(Guid.NewGuid(), Node, Yes, Answerer.ByAddress, Now)).Should().Be(SignalResult.RunOver);
    }

    [Fact]
    public async Task EndingARunThatExecutes_LeavesItsRowToItsOwner()
    {
        var run = await this.RunAsync();
        await this.History.EndExecutionAsync(run, ExecutionState.Completed, Now);

        (await this.Ownership.GetAsync(run))!.Owner.Should().Be(A);
    }

    [Fact]
    public async Task AnAnswerWhileTheRunEnds_IsNotLeftBehind_AndACancelDoesNotBlockAPark()
    {
        for (var round = 0; round < 50; round++)
        {
            var run = await this.RunAsync();
            await Task.WhenAll(
                Task.Run(() => this.Waits.SignalAsync(run, Node, Yes, Answerer.ByAddress, Now)),
                Task.Run(() => this.ParkAsync(run, null)),
                Task.Run(() => this.History.EndExecutionAsync(run, ExecutionState.Cancelled, Now))).WaitAsync(TimeSpan.FromSeconds(30));

            (await this.CountWaitsAsync(run)).Should().Be(0);
            (await this.History.GetExecutionAsync(run))!.State.Should().Be(ExecutionState.Cancelled);
            ((await this.Ownership.GetAsync(run))?.Owner).Should().BeOneOf(new[] { null, A });
        }
    }

    [Fact]
    public async Task PurgingAWorkflow_RemovesItsParkedRuns()
    {
        var run = await this.RunAsync();
        await this.ParkAsync(run, Now);

        await this.Provider.Workflows.PurgeAsync((await this.History.GetExecutionAsync(run))!.WorkflowId, null);

        (await this.Ownership.GetAsync(run)).Should().BeNull();
        (await this.CountWaitsAsync(run)).Should().Be(0);
    }

    [Fact]
    public async Task AnAnswerWhileTheWorkflowIsPurged_IsNotLeftBehind_AndNeitherBlocksTheOther()
    {
        for (var round = 0; round < 40; round++)
        {
            var run = await this.RunAsync();
            await this.ParkAsync(run, null);
            var workflow = (await this.History.GetExecutionAsync(run))!.WorkflowId;

            await Task.WhenAll(
                Task.Run(() => this.Provider.Workflows.PurgeAsync(workflow, null)),
                Task.Run(() => this.Waits.SignalAsync(run, Node, Yes, Answerer.ByAddress, Now)),
                Task.Run(() => this.Waits.TryWakeAsync(run, B))).WaitAsync(TimeSpan.FromSeconds(30));

            (await this.CountWaitsAsync(run)).Should().Be(0);
        }
    }

    [Fact]
    public async Task ParkingWithoutAWait_IsAMistake()
    {
        var park = async () => await this.Waits.TryParkAsync(new ParkedRun(await this.RunAsync(), A, 1, Yes, new Dictionary<string, DateTimeOffset?>(), Now));

        await park.Should().ThrowAsync<ArgumentException>("nothing would ever wake it");
    }

    protected abstract Task<long> CountAsync(string sql);

    private Task<long> CountWaitsAsync(Guid run) => this.CountAsync($"SELECT COUNT(*) FROM run_waits WHERE execution_id = '{run}'");

    private Task<ParkResult> ParkAsync(Guid run, DateTimeOffset? deadline, string owner = A, long sequence = 1, string node = Node)
        => this.Waits.TryParkAsync(new ParkedRun(run, owner, sequence, new byte[] { 9, 9 }, new Dictionary<string, DateTimeOffset?> { [node] = deadline }, Now));

    private async Task<(WaitState State, DateTimeOffset? At, int? Payload)> OutcomeAsync(Guid run, string owner = A)
    {
        var outcome = (await this.Waits.SettleAsync(run, owner, Node, timeOut: false, Now))!;
        return (outcome.State, outcome.At, outcome.Payload?.Single());
    }

    // A run that executes on A.
    protected async Task<Guid> RunAsync()
    {
        var workflow = await this.Provider.Workflows.CreateAsync(new WorkflowDefinition(
            Guid.Empty, "waits " + Guid.NewGuid(), null, new Version(1, 0), Arr<NodeDefinition>.Empty, Arr<ConnectionDefinition>.Empty, HashMap<string, VariableDefinition>.Empty));
        var run = Guid.NewGuid();
        await this.History.CreateExecutionAsync(new ExecutionRecord(run, workflow, ExecutionState.Running, Now));
        (await this.Ownership.TryCreateAsync(run, workflow, A, resumable: false)).Should().BeTrue();
        return run;
    }
}
