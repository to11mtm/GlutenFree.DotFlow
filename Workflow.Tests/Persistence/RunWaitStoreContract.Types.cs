// <copyright file="RunWaitStoreContract.Types.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Xunit;

/// <summary>Plan 15, T1: the type of a wait says who may answer it, and the store enforces that.</summary>
public abstract partial class RunWaitStoreContract
{
    private static readonly Answerer Admin = Answerer.SignedIn("root", new[] { "Admin" });
    private static readonly Answerer Responder = Answerer.SignedIn("rita", new[] { "Responder" });
    private static readonly Answerer Approver = Answerer.SignedIn("ann", new[] { "Viewer", "RefundApprover" }, "Mr. Smith");
    private static readonly Answerer Nobody = Answerer.SignedIn(null, Array.Empty<string>());
    private static readonly Answerer Unknown = Answerer.WithoutSignIn("ann");

    private IWaitTypeStore Types => this.Provider.WaitTypes!;

    [Fact]
    public async Task AnAnswerThatTheTypeDoesNotAllow_IsRefusedByTheStore_AndTheWaitStaysOpen()
    {
        var type = await this.TypeAsync(Role("RefundApprover"));
        var run = await this.WaitAsync(type, park: true);

        foreach (var by in new[] { Admin, Responder, Nobody, Unknown, Answerer.ByAddress, Answerer.SignedIn("bob", new[] { "refundapprover" }) })
        {
            (await this.Waits.SignalAsync(run, Node, No, by, Now)).Should().Be(SignalResult.NotAllowed, by.ToString());
        }

        (await this.OpenAsync(run)).Should().Be(new OpenWait(run, await this.WorkflowOfAsync(run), null, Node, type, Now, Now.AddDays(2)));
        (await this.Waits.FindDueAsync(Now, 1000)).Should().NotContain(run);

        (await this.Waits.SignalAsync(run, Node, Yes, Approver, Now)).Should().Be(SignalResult.StoredForParked);

        (await this.Waits.SignalAsync(run, Node, No, Approver, Now)).Should().Be(SignalResult.AlreadyAnswered);
        (await this.Waits.SignalAsync(run, Node, No, Admin, Now)).Should().Be(SignalResult.NotAllowed, "it isn't told more than before");
        (await this.OpenAsync(run)).Should().BeNull();
        await this.Waits.TryWakeAsync(run, A);
        var outcome = (await this.Waits.SettleAsync(run, A, Node, timeOut: false, Now))!;
        outcome.Payload.Should().Equal(Yes);
        JsonDocument.Parse(outcome.AnsweredBy!).RootElement.ToString().Should().Be("""{"way":"api","caller":"ann","verified":true,"onBehalfOf":"Mr. Smith"}""");
    }

    [Fact]
    public async Task ARoleThatIsTakenAwayWhileTheRunWaits_DoesNotAnswerAnyMore()
    {
        var run = await this.WaitAsync(await this.TypeAsync(Role("RefundApprover")));
        (await this.MayAnswerAsync(run, Approver)).Should().BeTrue();

        var without = Answerer.SignedIn("ann", new[] { "Viewer" });

        (await this.MayAnswerAsync(run, without)).Should().BeFalse();
        (await this.Waits.SignalAsync(run, Node, Yes, without, Now)).Should().Be(SignalResult.NotAllowed);
        (await this.Waits.SignalAsync(run, Node, Yes, Answerer.SignedIn("new", new[] { "RefundApprover" }), Now)).Should().Be(SignalResult.Stored, "a new colleague can");
    }

    [Fact]
    public async Task WhenTheTypeChangesWhileARunWaits_ThoseWhoAreNamedNowCanAnswer()
    {
        var type = await this.TypeAsync(Role("RefundApprover"));
        var run = await this.WaitAsync(type);

        await this.Types.SaveAsync(Type(type, Caller("ben")));

        (await this.Waits.SignalAsync(run, Node, No, Approver, Now)).Should().Be(SignalResult.NotAllowed);
        (await this.Waits.SignalAsync(run, Node, No, Answerer.SignedIn("BEN", new[] { "ben" }), Now)).Should().Be(SignalResult.NotAllowed, "a role isn't a caller, and case counts");
        (await this.Waits.SignalAsync(run, Node, No, Answerer.WithoutSignIn("ben"), Now)).Should().Be(SignalResult.NotAllowed, "anybody could claim that");
        (await this.Waits.SignalAsync(run, Node, Yes, Answerer.SignedIn("ben", Array.Empty<string>()), Now)).Should().Be(SignalResult.Stored);
    }

    [Fact]
    public async Task WhenTheTypeIsDeleted_NobodyCanAnswer_UntilItIsThereAgain()
    {
        var type = await this.TypeAsync();
        var run = await this.WaitAsync(type);
        await this.Types.DeleteAsync(type, fromSettings: false);

        foreach (var by in new[] { Admin, Responder, Unknown, Answerer.ByAddress })
        {
            (await this.Waits.SignalAsync(run, Node, No, by, Now)).Should().Be(SignalResult.NotAllowed, by.ToString());
            (await this.MayAnswerAsync(run, by)).Should().BeFalse();
        }

        await this.Types.SaveAsync(Type(type));
        (await this.Waits.SignalAsync(run, Node, Yes, Responder, Now)).Should().Be(SignalResult.Stored);
    }

    [Fact]
    public async Task AnAnswerByAddressAndOneThroughTheApiAtOnce_OneCounts_AndItIsKnownWhich()
    {
        var type = await this.TypeAsync(new[] { Role("RefundApprover") }, WaitWays.Address, WaitWays.Api);
        for (var round = 0; round < 30; round++)
        {
            var run = await this.WaitAsync(type);
            var address = Task.Run(() => this.Waits.SignalAsync(run, Node, Yes, Answerer.ByAddress, Now));
            var api = Task.Run(() => this.Waits.SignalAsync(run, Node, No, Approver, Now));

            var results = (await address, await api);

            results.Should().BeOneOf((SignalResult.Stored, SignalResult.AlreadyAnswered), (SignalResult.AlreadyAnswered, SignalResult.Stored));
            var outcome = (await this.Waits.SettleAsync(run, A, Node, timeOut: false, Now))!;
            var (payload, by) = results.Item1 == SignalResult.Stored ? (Yes, Answerer.ByAddress) : (No, Approver);
            outcome.Payload.Should().Equal(payload);
            outcome.AnsweredBy.Should().Be(by.ToJson());
        }
    }

    [Fact]
    public async Task ATypeThatChangesWhileSomebodyAnswers_IsCheckedAsItWasBeforeOrAfter_AndNeitherBlocksTheOther()
    {
        var type = await this.TypeAsync(Role("RefundApprover"));
        for (var round = 0; round < 40; round++)
        {
            await this.Types.SaveAsync(Type(type, Role("RefundApprover")));
            var run = await this.WaitAsync(type, park: round % 2 == 0);
            var change = Task.Run(() => this.Types.SaveAsync(Type(type, Role("Other"))));
            var answer = Task.Run(() => this.Waits.SignalAsync(run, Node, Yes, Approver, Now));

            await Task.WhenAll(change, answer).WaitAsync(TimeSpan.FromSeconds(30));

            (await answer).Should().BeOneOf(SignalResult.Stored, SignalResult.StoredForParked, SignalResult.NotAllowed);
            ((await this.OpenAsync(run)) is null).Should().Be(await answer != SignalResult.NotAllowed);
            (await this.Waits.SignalAsync(run, Node, Yes, Approver, Now)).Should().Be(SignalResult.NotAllowed, "the change is done");
            await this.History.EndExecutionAsync(run, ExecutionState.Cancelled, Now);
        }
    }

    [Fact]
    public async Task AnAnnouncedWait_IsProtectedBeforeTheRunGetsThere()
    {
        var type = await this.TypeAsync(new[] { Role("RefundApprover") }, WaitWays.Api);
        var run = await this.RunAsync();
        (await this.Waits.SignalAsync(run, Node, Yes, Approver, Now)).Should().Be(SignalResult.NoWait, "nobody knows yet who may");
        (await this.Waits.SignalAsync(run, Node, Yes, Unknown, Now)).Should().Be(SignalResult.NoWait);
        (await this.Waits.SignalAsync(Guid.NewGuid(), Node, Yes, Approver, Now)).Should().Be(SignalResult.RunOver);

        (await this.Waits.AnnounceAsync(run, Node, type)).Should().BeTrue();
        (await this.Waits.AnnounceAsync(run, Node, type)).Should().BeTrue("a node can run twice");

        (await this.Waits.GetTypeAsync(run, Node)).Should().Be(type);
        (await this.Waits.SignalAsync(run, Node, No, Answerer.ByAddress, Now)).Should().Be(SignalResult.NotAllowed);
        (await this.OpenAsync(run)).Should().BeNull("it hasn't begun");
        (await this.Waits.SignalAsync(run, Node, Yes, Approver, Now)).Should().Be(SignalResult.Stored);
        (await this.Waits.SettleAsync(run, A, Node, timeOut: false, Now, new WaitStart(Now, null, type)))!.Payload.Should().Equal(Yes);

        await this.History.EndExecutionAsync(run, ExecutionState.Completed, Now);
        (await this.Waits.AnnounceAsync(run, Node, type)).Should().BeFalse();
        (await this.CountWaitsAsync(run)).Should().Be(0);
    }

    [Fact]
    public async Task AnApprovalsQuestion_IsKept_UntilItIsAnswered_AndListed()
    {
        var type = await this.TypeAsync(Role("RefundApprover"));
        var run = await this.RunAsync();
        (await this.Waits.GetQuestionAsync(run, Node)).Should().BeNull();

        (await this.Waits.OpenApprovalAsync(run, Node, new NewApproval(type, new byte[] { 1, 2 }))).Stored.Should().BeTrue();
        (await this.Waits.OpenApprovalAsync(run, Node, new NewApproval(type, new byte[] { 0, 255, 7 }))).Stored.Should().BeTrue("it can ask again");
        await this.Waits.SettleAsync(run, A, Node, timeOut: false, Now, new WaitStart(Now, null, type));
        await this.ParkAsync(run, null);

        (await this.Waits.GetQuestionAsync(run, Node)).Should().Equal(0, 255, 7);
        (await this.OpenAsync(run))!.Question.Should().Equal(0, 255, 7);
        (await this.Waits.SignalAsync(run, Node, Yes, Approver, Now)).Should().Be(SignalResult.StoredForParked);
        await this.Waits.OpenApprovalAsync(run, Node, new NewApproval(type, new byte[] { 9 }));
        (await this.Waits.GetQuestionAsync(run, Node)).Should().Equal(new byte[] { 0, 255, 7 }, "what was answered stays");
    }

    [Fact]
    public async Task AWaitIsListedAsSoonAsItBegins_AndUntilItIsOver()
    {
        var type = await this.TypeAsync();
        var run = await this.RunAsync();
        (await this.OpenAsync(run)).Should().BeNull();

        (await this.Waits.SettleAsync(run, A, Node, timeOut: false, Now, new WaitStart(Now, Now.AddDays(1), type)))!.Since.Should().Be(Now);

        var expected = new OpenWait(run, await this.WorkflowOfAsync(run), null, Node, type, Now, Now.AddDays(1));
        (await this.OpenAsync(run)).Should().Be(expected, "a branch beside it can still work");
        await this.Waits.SettleAsync(run, A, Node, timeOut: false, Now, new WaitStart(Now.AddHours(1), Now.AddDays(1), type));
        (await this.OpenAsync(run)).Should().Be(expected, "another server that goes on with it doesn't know when it began");
        await this.ParkAsync(run, Now.AddDays(1));
        (await this.OpenAsync(run)).Should().Be(expected);
        await this.Waits.TryWakeAsync(run, B);
        (await this.OpenAsync(run)).Should().Be(expected);
        await this.Waits.SettleAsync(run, B, Node, timeOut: true, Now);
        (await this.OpenAsync(run)).Should().BeNull();
    }

    [Fact]
    public async Task WaitsCanBeFiltered_AndComeInPages_TheLongestWaitingFirst()
    {
        var (mine, other) = (await this.TypeAsync(), await this.TypeAsync());
        var runs = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            runs.Add(await this.WaitAsync(mine, since: Now.AddMinutes(5 - i)));
        }

        await this.WaitAsync(other);
        await this.Waits.SignalAsync(runs[0], Node, Yes, Admin, Now);

        var first = await this.Waits.ListAsync(new WaitFilter(Type: mine), new Pagination(1, 3));
        var second = await this.Waits.ListAsync(new WaitFilter(Type: mine), new Pagination(2, 3));

        (first.TotalCount, second.TotalCount).Should().Be((4, 4));
        first.Items.Concat(second.Items).Select(w => w.ExecutionId).Should().Equal(runs.Skip(1).Reverse());
        (await this.Waits.ListAsync(new WaitFilter(Type: mine, WorkflowId: await this.WorkflowOfAsync(runs[2])), new Pagination(1, 10)))
            .Items.Single().ExecutionId.Should().Be(runs[2]);
        (await this.Waits.ListAsync(new WaitFilter(Type: mine.ToUpperInvariant()), new Pagination(1, 10))).Items.Should().BeEmpty();
        (await this.Waits.ListAsync(new WaitFilter(Type: mine, CorrelationId: "order-1"), new Pagination(1, 10))).Items.Should().BeEmpty();
        var counts = await this.Types.CountWaitsAsync();
        (counts[mine], counts[other]).Should().Be((4, 1));
    }

    [Fact]
    public async Task WaitsAreFoundByTheirRunsReference()
    {
        var reference = "order " + Guid.NewGuid();
        var run = Guid.NewGuid();
        var workflow = Guid.NewGuid();
        await this.History.AcceptExecutionAsync(new ExecutionRecord(run, workflow, ExecutionState.Pending, Now, Request: new RunRequest(CorrelationId: reference)));
        await this.History.BeginExecutionAsync(new ExecutionRecord(run, workflow, ExecutionState.Running, Now, BeginToken: Guid.NewGuid()));
        await this.Ownership.TryCreateAsync(run, workflow, A, resumable: false);
        await this.Waits.SettleAsync(run, A, Node, timeOut: false, Now, new WaitStart(Now, null, null));

        var found = await this.Waits.ListAsync(new WaitFilter(CorrelationId: reference), new Pagination(1, 10));

        found.Items.Should().Equal(new OpenWait(run, workflow, reference, Node, null, Now, null));
    }

    // The list is a query and the check is code. They must never differ.
    [Fact]
    public async Task WhoSeesAWait_IsExactlyWhoMayAnswerIt()
    {
        var types = new[]
        {
            null,
            await this.TypeAsync(),
            await this.TypeAsync(Array.Empty<WaitResponder>(), WaitWays.Address),
            await this.TypeAsync(Role("RefundApprover")),
            await this.TypeAsync(Role("Admin"), Caller("ann")),
            await this.TypeAsync(new[] { Role("RefundApprover") }, WaitWays.Address),
            await this.TypeAsync(new[] { new WaitResponder("group", "RefundApprover") }, WaitWays.Api),
            "gone-" + Guid.NewGuid(),
        };
        foreach (var type in types)
        {
            var run = await this.WaitAsync(type);
            foreach (var by in new[] { Admin, Responder, Approver, Nobody, Unknown, Answerer.SignedIn("ann", new[] { "Viewer" }), Answerer.SignedIn("ann ", new[] { "RefundApprover " }) })
            {
                var allowed = WaitRule.Check(type, type is null ? null : await this.Types.GetAsync(type), by) is null;
                (await this.MayAnswerAsync(run, by)).Should().Be(allowed, "{0} with {1}", type, by);
            }
        }
    }

    [Fact]
    public async Task ATypeCanBeSavedChangedAndDeleted()
    {
        var id = "Type." + Guid.NewGuid();
        (await this.Types.GetAsync(id)).Should().BeNull();
        var type = new WaitType(id, "Refunds ✓", new[] { Caller("ann"), Role("a"), Role("b") }, new[] { WaitWays.Address, "source:payments" });

        (await this.Types.SaveAsync(type)).Should().BeTrue();
        (await this.Types.GetAsync(id)).Should().BeEquivalentTo(type);
        (await this.Types.GetAsync(id.ToLowerInvariant())).Should().BeNull("case counts");
        await this.Types.SaveAsync(type with { DisplayName = null, Responders = new[] { Role("b") }, Ways = new[] { WaitWays.Api } });

        var changed = (await this.Types.ListAsync()).Single(t => t.Id == id);
        changed.Should().BeEquivalentTo(new WaitType(id, null, new[] { Role("b") }, new[] { WaitWays.Api }));
        (await this.Types.DeleteAsync(id, fromSettings: true)).Should().BeFalse("it isn't from there");
        (await this.Types.DeleteAsync(id, fromSettings: false)).Should().BeTrue();
        (await this.Types.DeleteAsync(id, fromSettings: false)).Should().BeFalse();
        (await this.Types.SaveAsync(Type(id))).Should().BeTrue();
        (await this.Types.GetAsync(id))!.Responders.Should().BeEmpty("nothing of the deleted one is left");
    }

    [Fact]
    public async Task ATypeOfTheSettings_IsChangedOnlyByThem()
    {
        var id = await this.TypeAsync(Role("mine"));
        (await this.Types.SaveAsync(Type(id, Role("theirs")) with { FromSettings = true })).Should().BeTrue("the settings win");

        (await this.Types.SaveAsync(Type(id, Role("mine")))).Should().BeFalse();
        (await this.Types.DeleteAsync(id, fromSettings: false)).Should().BeFalse();
        (await this.Types.GetAsync(id)).Should().BeEquivalentTo(Type(id, Role("theirs")) with { FromSettings = true });
        (await this.Types.SaveAsync(Type(id) with { FromSettings = true })).Should().BeTrue();
        (await this.Types.DeleteAsync(id, fromSettings: true)).Should().BeTrue();
    }

    [Fact]
    public async Task ATypeSavedAtTheSameTime_IsOneOfThem()
    {
        for (var round = 0; round < 10; round++)
        {
            var id = "race-" + Guid.NewGuid();
            await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => this.Types.SaveAsync(
                Type(id, Role($"r{i}"), Caller($"r{i}")) with { FromSettings = i == 0 })))).WaitAsync(TimeSpan.FromSeconds(30));

            var type = (await this.Types.GetAsync(id))!;
            type.FromSettings.Should().BeTrue("nobody else can replace it");
            type.Responders.Should().BeEquivalentTo(new[] { Role("r0"), Caller("r0") });
        }
    }

    /// <summary>
    /// Stops an answer between the check of its type and its commit, and shows that the type can't change meanwhile. SQLite needs no such
    /// test: it has one writer at a time.
    /// </summary>
    /// <param name="open">Opens a connection to the database.</param>
    /// <param name="ownSession">Asks for the id of the connection's session.</param>
    /// <param name="lockWait">Takes a shared lock on the wait of the run <c>@run</c>, which lets others read it but not change it.</param>
    /// <param name="blockedBy">Asks for the id of a session that waits for a lock of the session <c>@blocker</c>.</param>
    /// <returns>A task.</returns>
    protected async Task ATypeCannotChangeUntilTheAnswerIsStoredAsync(Func<Task<DbConnection>> open, string ownSession, string lockWait, string blockedBy)
    {
        var type = await this.TypeAsync(Role("RefundApprover"));
        var (run, second) = (await this.WaitAsync(type), await this.WaitAsync(type));
        await using var observer = await open();
        await using var holder = await open();
        var holderSession = await AskAsync(holder, null, ownSession);
        Task<SignalResult> answer;
        Task<bool> save;
        await using (var held = await holder.BeginTransactionAsync())
        {
            (await AskAsync(holder, held, lockWait, ("@run", run))).Should().NotBeNull("the row has to be there to be locked");

            answer = Task.Run(() => this.Waits.SignalAsync(run, Node, Yes, Approver, Now));
            var answering = await BlockedAsync(holderSession!, answer, "the answer");
            save = Task.Run(() => this.Types.SaveAsync(Type(type, Role("Other"))));
            await BlockedAsync(answering, save, "the change of the type");

            await held.RollbackAsync();
        }

        (await answer.WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(SignalResult.Stored, "it was allowed when it was checked");
        (await save.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
        (await this.Waits.SignalAsync(second, Node, Yes, Approver, Now)).Should().Be(SignalResult.NotAllowed, "the new rules count now");

        async Task<object> BlockedAsync(object blocker, Task call, string what)
        {
            for (var i = 0; i < 1000; i++)
            {
                if (await AskAsync(observer, null, blockedBy, ("@blocker", blocker)) is { } session)
                {
                    return session;
                }

                call.IsCompleted.Should().BeFalse("{0} has to wait, but it is done", what);
                await Task.Delay(20);
            }

            throw new TimeoutException($"The database never said that {what} waits.");
        }

        static async Task<object?> AskAsync(DbConnection connection, DbTransaction? transaction, string sql, params (string Name, object Value)[] parameters)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            foreach (var (name, value) in parameters)
            {
                var parameter = command.CreateParameter();
                (parameter.ParameterName, parameter.Value) = (name, value);
                command.Parameters.Add(parameter);
            }

            return await command.ExecuteScalarAsync();
        }
    }

    /// <summary>Checks a run that was parked at 'approval' by a version without types.</summary>
    /// <param name="upgraded">The upgraded database.</param>
    /// <param name="run">The run.</param>
    /// <returns>A task.</returns>
    protected static async Task AnOldWaitStillWorksAsync(IPersistenceProvider upgraded, Guid run)
    {
        var waits = upgraded.RunWaits!;
        var open = (await waits.ListAsync(new WaitFilter(AnswerableBy: Responder), new Pagination(1, 10))).Items.Single();
        (open.ExecutionId, open.NodeId, open.Type, open.Since).Should().Be((run, Node, null, Now));
        (await waits.SignalAsync(run, Node, No, Approver, Now)).Should().Be(SignalResult.NotAllowed);
        (await waits.SignalAsync(run, Node, Yes, Answerer.ByAddress, Now)).Should().Be(SignalResult.StoredForParked);
        (await waits.TryWakeAsync(run, A)).Should().BeTrue();
        (await waits.SettleAsync(run, A, Node, timeOut: false, Now))!.AnsweredBy.Should().Be("""{"way":"address"}""");
    }

    private static WaitResponder Role(string name) => new(WaitResponderKinds.Role, name);

    private static WaitResponder Caller(string id) => new(WaitResponderKinds.Caller, id);

    private static WaitType Type(string id, params WaitResponder[] responders) => new(id, null, responders, WaitType.DefaultWays(responders.Length > 0));

    private Task<string> TypeAsync(params WaitResponder[] responders) => this.TypeAsync(responders, WaitType.DefaultWays(responders.Length > 0).ToArray());

    private async Task<string> TypeAsync(WaitResponder[] responders, params string[] ways)
    {
        var id = "type-" + Guid.NewGuid();
        (await this.Types.SaveAsync(new WaitType(id, null, responders, ways))).Should().BeTrue();
        return id;
    }

    // A run that waits, on A or parked.
    private async Task<Guid> WaitAsync(string? type, bool park = false, DateTimeOffset? since = null)
    {
        var run = await this.RunAsync();
        await this.Waits.SettleAsync(run, A, Node, timeOut: false, Now, new WaitStart(since ?? Now, Now.AddDays(2), type));
        if (park)
        {
            (await this.ParkAsync(run, Now.AddDays(2))).Should().Be(ParkResult.Parked);
        }

        return run;
    }

    private async Task<OpenWait?> OpenAsync(Guid run)
        => (await this.Waits.ListAsync(new WaitFilter(ExecutionId: run), new Pagination(1, 10))).Items.SingleOrDefault();

    private async Task<bool> MayAnswerAsync(Guid run, Answerer by)
        => (await this.Waits.ListAsync(new WaitFilter(ExecutionId: run, AnswerableBy: by), new Pagination(1, 10))).TotalCount == 1;

    private async Task<Guid> WorkflowOfAsync(Guid run) => (await this.History.GetExecutionAsync(run))!.WorkflowId;
}
