// <copyright file="CompletionNoticesContract.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using LanguageExt;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Xunit;

/// <summary>Plan 13, G6: what every store that keeps completion notices must do.</summary>
public abstract class CompletionNoticesContract
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    // Tests share a database, so each has an endpoint of its own.
    private readonly string endpoint = "e" + Guid.NewGuid().ToString("N");

    protected abstract IPersistenceProvider Provider { get; }

    private IExecutionHistoryRepository History => this.Provider.ExecutionHistory;

    private ICompletionNotices Notices => this.Provider.CompletionNotices!;

    // Later than any notice was created, whatever the clock's resolution.
    private static DateTimeOffset Soon => DateTimeOffset.UtcNow.AddSeconds(1);

    [Fact]
    public async Task TheEndOfARun_WritesOneNotice_WithWhatHappened_ButNotItsOutputs()
    {
        var run = await this.RunAsync();
        (await this.AllAsync()).Should().BeEmpty("it hasn't ended");
        var outputs = new Dictionary<string, object?> { ["n.out"] = "private" };
        (await this.History.EndExecutionAsync(run.ExecutionId, ExecutionState.Completed, run.StartedAt.AddSeconds(5), outputs: outputs)).Should().Be(EndExecutionResult.Ended);
        (await this.History.EndExecutionAsync(run.ExecutionId, ExecutionState.Failed, run.StartedAt.AddSeconds(6), "late")).Should().Be(EndExecutionResult.Unchanged);

        var notice = (await this.AllAsync()).Should().ContainSingle().Subject;

        (notice.ExecutionId, notice.State, notice.Attempts).Should().Be((run.ExecutionId, CompletionNoticeState.Waiting, 0));
        var payload = JsonDocument.Parse(notice.Payload).RootElement;
        payload.GetProperty("noticeId").GetGuid().Should().Be(notice.Id);
        payload.GetProperty("executionId").GetGuid().Should().Be(run.ExecutionId);
        payload.GetProperty("workflowId").GetGuid().Should().Be(run.WorkflowId);
        payload.GetProperty("workflowRevision").GetInt32().Should().Be(3);
        payload.GetProperty("state").GetString().Should().Be("Completed");
        payload.GetProperty("correlationId").GetString().Should().Be("ref");
        payload.GetProperty("startedAt").GetDateTimeOffset().Should().Be(run.StartedAt);
        payload.GetProperty("completedAt").GetDateTimeOffset().Should().Be(run.StartedAt.AddSeconds(5));
        payload.GetProperty("outputsSaved").GetBoolean().Should().BeTrue();
        notice.Payload.Should().NotContain("private");
    }

    [Fact]
    public async Task OnlyAnEndThatHappened_OfARunThatAskedForIt_WritesANotice()
    {
        var silent = await this.RunAsync(callback: false);
        await this.History.EndExecutionAsync(silent.ExecutionId, ExecutionState.Completed, DateTimeOffset.UtcNow);
        var pending = await this.RunAsync();
        await this.History.EndExecutionAsync(pending.ExecutionId, ExecutionState.Failed, DateTimeOffset.UtcNow, onlyFrom: ExecutionState.Running);

        (await this.AllAsync()).Should().BeEmpty();
        (await this.Notices.ListAsync(null, null, new Pagination(1, 100))).Items.Should().NotContain(n => n.ExecutionId == silent.ExecutionId);
    }

    [Fact]
    public async Task ARunThatIsCleanedUp_WritesANoticeToo()
    {
        var run = await this.RunAsync(accepted: DateTimeOffset.UtcNow.AddHours(-1));

        await LeftBehindRuns.FailNeverStartedAsync(this.History, TimeSpan.FromMinutes(5), default);

        var notice = (await this.AllAsync()).Should().ContainSingle().Subject;
        notice.ExecutionId.Should().Be(run.ExecutionId);
        JsonDocument.Parse(notice.Payload).RootElement.GetProperty("error").GetString().Should().Be(LeftBehindRuns.NeverStarted);
    }

    [Fact]
    public async Task IfTheNoticeCannotBeWritten_TheRunHasNotEnded()
    {
        var run = await this.RunAsync();
        var time = DateTimeOffset.UtcNow.ToString("O");
        await this.ExecuteSqlAsync(
            "INSERT INTO completion_notices (id, execution_id, endpoint, payload, state, created_at, since, attempts, next_attempt_at) "
            + $"VALUES ('{Guid.NewGuid()}', '{run.ExecutionId}', 'in the way', '', 'Delivered', '{time}', '{time}', 0, '{time}')");

        var end = () => this.History.EndExecutionAsync(run.ExecutionId, ExecutionState.Completed, DateTimeOffset.UtcNow);

        await end.Should().ThrowAsync<Exception>();
        (await this.History.GetExecutionAsync(run.ExecutionId))!.State.Should().Be(ExecutionState.Pending, "an end without its notice would never be told");
    }

    [Fact]
    public async Task ANoticeIsTakenByOne_UntilItsLeaseIsOver()
    {
        var ids = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            ids.Add(await this.EndedAsync());
        }

        var now = Soon;
        var taken = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => this.Notices.TakeDueAsync(this.endpoint, now, Lease, 10))));

        taken.SelectMany(t => t).Select(n => n.ExecutionId).Should().BeEquivalentTo(ids, "each is taken once");
        taken.SelectMany(t => t).Should().OnlyContain(n => n.Attempts == 1 && n.Lease != null);
        (await this.Notices.TakeDueAsync(this.endpoint, now + Lease - TimeSpan.FromSeconds(1), Lease, 10)).Should().BeEmpty();
        (await this.Notices.TakeDueAsync("another", now + Lease, Lease, 10)).Should().BeEmpty();
        (await this.Notices.TakeDueAsync(this.endpoint, now + Lease, Lease, 4)).Should().HaveCount(4).And.OnlyContain(n => n.Attempts == 2);
    }

    [Fact]
    public async Task AFailureReportedTooLate_ChangesNothing_ButADeliveryCounts()
    {
        await this.EndedAsync();
        var now = Soon;
        var slow = (await this.Notices.TakeDueAsync(this.endpoint, now, Lease, 10)).Single();
        var current = (await this.Notices.TakeDueAsync(this.endpoint, now + Lease, Lease, 10)).Single();

        await this.Notices.MarkFailedAsync(slow, "too late", null);
        (await this.AllAsync()).Single().Should().BeEquivalentTo(current, "another node is at it");

        await this.Notices.MarkDeliveredAsync(slow.Id, now);
        await this.Notices.MarkFailedAsync(current, "HTTP 500", now);
        var delivered = (await this.AllAsync()).Single();
        (delivered.State, delivered.LastError).Should().Be((CompletionNoticeState.Delivered, null));
        delivered.DeliveredAt.Should().BeCloseTo(now, TimeSpan.FromMilliseconds(1));
        (await this.Notices.TakeDueAsync(this.endpoint, now.AddDays(1), Lease, 10)).Should().BeEmpty();
        (await this.Notices.RetryAsync(slow.Id, now)).Should().BeFalse();
    }

    [Fact]
    public async Task ANoticeThatWasGivenUp_WaitsForAnAdministrator()
    {
        var run = await this.EndedAsync();
        await this.EndedAsync();
        var now = Soon;
        var notice = (await this.Notices.TakeDueAsync(this.endpoint, now, Lease, 10)).Single(n => n.ExecutionId == run);
        await this.Notices.MarkFailedAsync(notice, "HTTP 500", now.AddMinutes(5));
        (await this.Notices.TakeDueAsync(this.endpoint, now.AddMinutes(4), Lease, 10)).Should().NotContain(n => n.Id == notice.Id);
        notice = (await this.Notices.TakeDueAsync(this.endpoint, now.AddMinutes(6), Lease, 10)).Single(n => n.Id == notice.Id);

        await this.Notices.MarkFailedAsync(notice, "HTTP 503", null);

        (await this.Notices.TakeDueAsync(this.endpoint, now.AddDays(1), Lease, 10)).Should().NotContain(n => n.Id == notice.Id);
        var givenUp = (await this.Notices.ListAsync(CompletionNoticeState.GivenUp, this.endpoint, new Pagination(1, 10))).Items.Single();
        (givenUp.Id, givenUp.LastError, givenUp.Attempts).Should().Be((notice.Id, "HTTP 503", 2));

        var later = now.AddDays(8);
        (await this.Notices.RetryAsync(notice.Id, later)).Should().BeTrue();
        (await this.Notices.RetryAsync(Guid.NewGuid(), later)).Should().BeNull();
        var again = (await this.Notices.TakeDueAsync(this.endpoint, later, Lease, 10)).Single(n => n.Id == notice.Id);
        again.Attempts.Should().Be(1);
        again.Since.Should().BeCloseTo(later, TimeSpan.FromMilliseconds(1), "the time until it is given up starts anew");
        again.Payload.Should().Be(notice.Payload);
    }

    [Fact]
    public async Task PurgingAWorkflow_KeepsTheNoticesThatStillHaveToBeSent()
    {
        var workflow = await this.Provider.Workflows.CreateAsync(new WorkflowDefinition(
            Guid.Empty, "purged " + this.endpoint, null, new Version(1, 0), Arr<NodeDefinition>.Empty, Arr<ConnectionDefinition>.Empty, HashMap<string, VariableDefinition>.Empty));
        var told = await this.EndedAsync(workflow);
        await this.Notices.MarkDeliveredAsync((await this.AllAsync()).Single().Id, DateTimeOffset.UtcNow);
        var waiting = await this.EndedAsync(workflow);

        (await this.Provider.Workflows.PurgeAsync(workflow, null)).Should().BeTrue();

        (await this.History.GetExecutionAsync(told)).Should().BeNull();
        (await this.AllAsync()).Select(n => n.ExecutionId).Should().Equal(waiting);
    }

    [Fact]
    public async Task EndsAndNodeRecords_WrittenAtTheSameTime_AllGoThrough()
    {
        // Many runs share a store, and the engine tries to write a node record only once.
        var runs = new List<ExecutionRecord>();
        for (var i = 0; i < 25; i++)
        {
            runs.Add(await this.RunAsync());
        }

        await Task.WhenAll(runs.SelectMany(r => new[]
        {
            Task.Run(() => this.History.EndExecutionAsync(r.ExecutionId, ExecutionState.Completed, DateTimeOffset.UtcNow) as Task),
            Task.Run(() => this.History.RecordNodeExecutionAsync(new NodeExecutionRecord(r.ExecutionId, "n1", NodeExecutionState.Completed, r.StartedAt))),
            Task.Run(() => this.Notices.TakeDueAsync(this.endpoint, Soon, Lease, 5) as Task),
        }));

        (await this.AllAsync()).Should().HaveCount(25);
        foreach (var run in runs)
        {
            (await this.History.GetNodeExecutionsAsync(run.ExecutionId)).Should().ContainSingle();
        }
    }

    protected abstract Task ExecuteSqlAsync(string sql);

    private async Task<Guid> EndedAsync(Guid? workflow = null)
    {
        var run = await this.RunAsync(workflow: workflow);
        await this.History.EndExecutionAsync(run.ExecutionId, ExecutionState.Completed, DateTimeOffset.UtcNow);
        return run.ExecutionId;
    }

    private async Task<ExecutionRecord> RunAsync(bool callback = true, DateTimeOffset? accepted = null, Guid? workflow = null)
    {
        workflow ??= await this.Provider.Workflows.CreateAsync(new WorkflowDefinition(
            Guid.Empty, "notices " + Guid.NewGuid(), null, new Version(1, 0), Arr<NodeDefinition>.Empty, Arr<ConnectionDefinition>.Empty, HashMap<string, VariableDefinition>.Empty));
        var at = accepted ?? DateTimeOffset.UtcNow;
        var run = new ExecutionRecord(
            Guid.NewGuid(),
            workflow.Value,
            ExecutionState.Pending,
            new DateTimeOffset(at.Ticks - (at.Ticks % TimeSpan.TicksPerSecond), TimeSpan.Zero), // Postgres keeps microseconds
            WorkflowRevision: 3,
            Request: new RunRequest("ref", Callback: callback ? this.endpoint : null));
        (await this.History.AcceptExecutionAsync(run)).Should().BeTrue();
        return run;
    }

    private async Task<IReadOnlyList<CompletionNotice>> AllAsync()
        => (await this.Notices.ListAsync(null, this.endpoint, new Pagination(1, 100))).Items;
}
