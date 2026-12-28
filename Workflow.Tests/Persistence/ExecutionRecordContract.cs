// <copyright file="ExecutionRecordContract.cs" company="GlutenFree">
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
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Xunit;

/// <summary>
/// Plan 13, G3: accepting, beginning and ending a run. Run against SQLite and the in-memory history here, and
/// Postgres and NATS in the integration tests.
/// </summary>
public abstract class ExecutionRecordContract
{
    private static readonly DateTimeOffset Accepted = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    protected abstract IExecutionHistoryRepository History { get; }

    /// <summary>Gets a value indicating whether the store refuses a node record that names no node, as databases do.</summary>
    protected virtual bool RefusesARecordWithoutANode => true;

    /// <summary>Makes a workflow that runs can refer to.</summary>
    protected virtual Task<Guid> WorkflowAsync() => Task.FromResult(Guid.NewGuid());

    protected static WorkflowDefinition Definition() => new(
        Guid.Empty,
        "runs",
        null,
        new Version(1, 0, 0),
        Arr<NodeDefinition>.Empty,
        Arr<ConnectionDefinition>.Empty,
        HashMap<string, VariableDefinition>.Empty);

    [Fact]
    public async Task Accepted_begun_and_ended()
    {
        var run = await this.AcceptAsync();
        var pending = (await this.History.GetExecutionAsync(run.ExecutionId))!;
        (pending.State, pending.StartedAt, pending.TriggeredBy, pending.WorkflowRevision).Should().Be((ExecutionState.Pending, Accepted, "ann", 3));
        pending.Inputs.Should().BeNull("which inputs are secret isn't known yet");

        var started = Accepted.AddSeconds(2);
        (await this.History.BeginExecutionAsync(Begin(run) with { StartedAt = started, WorkflowRevision = 4, TriggeredBy = null })).Should().BeTrue();
        var running = (await this.History.GetExecutionAsync(run.ExecutionId))!;
        (running.State, running.StartedAt, running.TriggeredBy, running.WorkflowRevision).Should().Be((ExecutionState.Running, started, "ann", 4));
        ((JsonElement?)JsonSerializer.SerializeToElement(running.Inputs))!.Value.GetProperty("x").GetInt32().Should().Be(1);

        var ended = started.AddSeconds(3);
        (await this.History.EndExecutionAsync(run.ExecutionId, ExecutionState.Failed, ended, "broken")).Should().Be(EndExecutionResult.Ended);
        var over = (await this.History.GetExecutionAsync(run.ExecutionId))!;
        (over.State, over.CompletedAt, over.Error, over.StartedAt).Should().Be((ExecutionState.Failed, ended, "broken", started));
        over.Inputs.Should().ContainKey("x");
    }

    [Fact]
    public async Task A_run_is_accepted_once()
    {
        var run = await this.AcceptAsync();
        (await this.History.BeginExecutionAsync(Begin(run))).Should().BeTrue();

        (await this.History.AcceptExecutionAsync(run with { TriggeredBy = "bob" })).Should().BeFalse();

        var known = (await this.History.GetExecutionAsync(run.ExecutionId))!;
        (known.State, known.TriggeredBy).Should().Be((ExecutionState.Running, "ann"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Of_many_executors_one_begins_the_run(bool accepted)
    {
        var run = accepted ? await this.AcceptAsync() : await this.RunAsync();
        var begins = Enumerable.Range(0, 10).Select(_ => Begin(run)).ToArray();

        var results = await Task.WhenAll(begins.Select(b => Task.Run(() => this.History.BeginExecutionAsync(b))));

        results.Count(r => r).Should().Be(1);
        var winner = begins[Array.IndexOf(results, true)];
        (await this.History.GetExecutionAsync(run.ExecutionId))!.BeginToken.Should().Be(winner.BeginToken);
        (await this.History.BeginExecutionAsync(winner)).Should().BeTrue("its answer may have been lost, so it may ask again");
        (await this.History.BeginExecutionAsync(Begin(run))).Should().BeFalse();
    }

    [Fact]
    public async Task A_run_that_ended_is_not_begun()
    {
        var run = await this.AcceptAsync();
        await this.History.EndExecutionAsync(run.ExecutionId, ExecutionState.Cancelled, Accepted, "Cancelled by ann");

        (await this.History.BeginExecutionAsync(Begin(run))).Should().BeFalse();

        (await this.History.GetExecutionAsync(run.ExecutionId))!.State.Should().Be(ExecutionState.Cancelled);
    }

    [Fact]
    public async Task The_first_end_stays()
    {
        var run = await this.AcceptAsync();
        await this.History.BeginExecutionAsync(Begin(run));
        var states = new[] { ExecutionState.Completed, ExecutionState.Failed, ExecutionState.Cancelled };

        var results = await Task.WhenAll(Enumerable.Range(0, 9).Select(i => Task.Run(
            () => this.History.EndExecutionAsync(run.ExecutionId, states[i % 3], Accepted.AddSeconds(i), $"end {i}"))));

        results.Should().OnlyContain(r => r == EndExecutionResult.Ended || r == EndExecutionResult.Unchanged);
        var winner = Array.IndexOf(results, EndExecutionResult.Ended);
        results.Count(r => r == EndExecutionResult.Ended).Should().Be(1);
        var over = (await this.History.GetExecutionAsync(run.ExecutionId))!;
        (over.State, over.CompletedAt, over.Error).Should().Be((states[winner % 3], Accepted.AddSeconds(winner), $"end {winner}"));
    }

    [Fact]
    public async Task The_outputs_are_saved_with_the_end_and_stay()
    {
        var run = await this.AcceptAsync();
        await this.History.BeginExecutionAsync(Begin(run));
        var outputs = new Dictionary<string, object?> { ["last.total"] = JsonSerializer.SerializeToElement(new { sum = 12.5 }), ["last.note"] = null };
        await this.History.EndExecutionAsync(run.ExecutionId, ExecutionState.Completed, Accepted, outputs: outputs);
        await this.History.EndExecutionAsync(run.ExecutionId, ExecutionState.Completed, Accepted, outputs: new Dictionary<string, object?> { ["last.total"] = 1 });

        var saved = (await this.History.GetExecutionAsync(run.ExecutionId))!;
        JsonSerializer.Serialize(saved.Outputs!.OrderBy(o => o.Key).ToDictionary(o => o.Key, o => o.Value))
            .Should().Be("""{"last.note":null,"last.total":{"sum":12.5}}""");
        saved.Inputs.Should().ContainKey("x");
    }

    [Fact]
    public async Task No_results_and_lost_results_are_different()
    {
        var (none, lost) = (await this.AcceptAsync(), await this.AcceptAsync());
        await this.History.EndExecutionAsync(none.ExecutionId, ExecutionState.Completed, Accepted, outputs: new Dictionary<string, object?>());
        await this.History.EndExecutionAsync(lost.ExecutionId, ExecutionState.Completed, Accepted);

        (await this.History.GetExecutionAsync(none.ExecutionId))!.Outputs.Should().NotBeNull().And.BeEmpty();
        (await this.History.GetExecutionAsync(lost.ExecutionId))!.Outputs.Should().BeNull();
    }

    [Fact]
    public async Task An_end_can_require_the_state_it_ends()
    {
        var run = await this.AcceptAsync();
        (await this.History.EndExecutionAsync(run.ExecutionId, ExecutionState.Failed, Accepted, onlyFrom: ExecutionState.Running)).Should().Be(EndExecutionResult.Unchanged);
        await this.History.BeginExecutionAsync(Begin(run));
        (await this.History.EndExecutionAsync(run.ExecutionId, ExecutionState.Failed, Accepted, onlyFrom: ExecutionState.Pending)).Should().Be(EndExecutionResult.Unchanged);
        (await this.History.GetExecutionAsync(run.ExecutionId))!.State.Should().Be(ExecutionState.Running);

        (await this.History.EndExecutionAsync(run.ExecutionId, ExecutionState.Failed, Accepted, onlyFrom: ExecutionState.Running)).Should().Be(EndExecutionResult.Ended);
    }

    [Fact]
    public async Task An_end_needs_a_record_and_a_final_state()
    {
        var unknown = Guid.NewGuid();
        (await this.History.EndExecutionAsync(unknown, ExecutionState.Completed, Accepted)).Should().Be(EndExecutionResult.Missing);
        (await this.History.GetExecutionAsync(unknown)).Should().BeNull();

        var run = await this.AcceptAsync();
        var end = () => this.History.EndExecutionAsync(run.ExecutionId, ExecutionState.Paused, Accepted);
        await end.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task Runs_are_found_by_state_and_age_oldest_first()
    {
        // The stores of some tests are shared, so look only at these runs, which are older than all others.
        var old = new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var runs = new List<Guid>();
        foreach (var day in new[] { 3, 1, 2, 4 })
        {
            runs.Add((await this.AcceptAsync(old.AddDays(day))).ExecutionId);
        }

        await this.History.EndExecutionAsync(runs[3], ExecutionState.Failed, Accepted);

        async Task<Guid[]> Find(DateTimeOffset before, int limit)
            => (await this.History.GetExecutionsInStateAsync(ExecutionState.Pending, before, limit)).Select(r => r.ExecutionId).ToArray();

        (await Find(old.AddDays(10), 100)).Should().Equal(runs[1], runs[2], runs[0]);
        (await Find(old.AddDays(10), 2)).Should().Equal(runs[1], runs[2]);
        (await Find(old.AddDays(2), 100)).Should().Equal(new[] { runs[1] }, "the time is exclusive");
    }

    [Fact]
    public async Task An_error_with_any_character_can_be_recorded()
    {
        var run = await this.AcceptAsync();
        await this.History.RecordNodeExecutionAsync(new NodeExecutionRecord(run.ExecutionId, "n", NodeExecutionState.Failed, Accepted, Error: "unexpected '\0' in file"));

        (await this.History.EndExecutionAsync(run.ExecutionId, ExecutionState.Failed, Accepted, "unexpected '\0' in file")).Should().Be(EndExecutionResult.Ended);

        (await this.History.GetExecutionAsync(run.ExecutionId))!.Error.Should().StartWith("unexpected '");
        (await this.History.GetNodeExecutionsAsync(run.ExecutionId)).Single().Error.Should().StartWith("unexpected '");
    }

    [Theory]
    [InlineData("node-1")]
    [InlineData("my node")]
    [InlineData("größe")]
    [InlineData("a..b.")]
    [InlineData("変数 *>")]
    public async Task A_node_id_can_have_any_characters(string node)
    {
        var run = await this.AcceptAsync();

        // Twice, as in a loop: both have to stay.
        await this.History.RecordNodeExecutionAsync(new NodeExecutionRecord(run.ExecutionId, node, NodeExecutionState.Completed, Accepted));
        await this.History.RecordNodeExecutionAsync(new NodeExecutionRecord(run.ExecutionId, node, NodeExecutionState.Completed, Accepted.AddSeconds(1)));

        (await this.History.GetNodeExecutionsAsync(run.ExecutionId)).Select(n => n.NodeId).Should().Equal(node, node);
    }

    [Fact]
    public async Task An_error_of_any_length_can_be_recorded()
    {
        // A store that refuses it leaves the run unfinished: the executor can only write the same end again.
        var error = new string('x', 100_000) + " the end";
        var run = await this.AcceptAsync();
        await this.History.RecordNodeExecutionAsync(new NodeExecutionRecord(run.ExecutionId, "n", NodeExecutionState.Failed, Accepted, Error: error));

        (await this.History.EndExecutionAsync(run.ExecutionId, ExecutionState.Failed, Accepted, error)).Should().Be(EndExecutionResult.Ended);

        (await this.History.GetExecutionAsync(run.ExecutionId))!.Error.Should().Be(error);
        (await this.History.GetNodeExecutionsAsync(run.ExecutionId)).Single().Error.Should().Be(error);
    }

    [Fact]
    public async Task Of_many_requests_with_one_key_one_is_accepted()
    {
        var key = new RequestKey("ann", $"order {Guid.NewGuid()}", "salt", "hash");
        var workflow = await this.WorkflowAsync();
        ExecutionRecord Run(RequestKey? k) => new(Guid.NewGuid(), workflow, ExecutionState.Pending, Accepted, Request: new RunRequest("ref", "bob", k));
        var runs = Enumerable.Range(0, 10).Select(_ => Run(key)).ToArray();
        if (!this.History.SupportsRequestKeys)
        {
            var accept = () => this.History.AcceptExecutionAsync(runs[0]);
            await accept.Should().ThrowAsync<NotSupportedException>("ignoring the key would be a broken promise");
            var callback = () => this.History.AcceptExecutionAsync(runs[0] with { Request = new RunRequest(Callback: "endpoint") });
            await callback.Should().ThrowAsync<NotSupportedException>("nobody would ever be told");
            return;
        }

        var results = await Task.WhenAll(runs.Select(r => Task.Run(() => this.History.AcceptExecutionAsync(r))));

        results.Count(r => r).Should().Be(1);
        var known = (await this.History.FindByRequestKeyAsync("ann", key.Key))!;
        known.ExecutionId.Should().Be(runs[Array.IndexOf(results, true)].ExecutionId);
        known.Request.Should().Be(new RunRequest("ref", "bob", key));

        (await this.History.FindByRequestKeyAsync("eve", key.Key)).Should().BeNull();
        (await this.History.AcceptExecutionAsync(Run(key with { Caller = "eve" }))).Should().BeTrue("another caller's key is another key");
        (await this.History.AcceptExecutionAsync(Run(null))).Should().BeTrue();
        (await this.History.AcceptExecutionAsync(Run(null))).Should().BeTrue("runs without a key don't collide");
    }

    [Fact]
    public async Task What_the_caller_told_stays_with_the_run_and_can_be_searched()
    {
        var reference = $"ticket {Guid.NewGuid()}";
        var runs = new List<ExecutionRecord>();
        for (var i = 0; i < 3; i++)
        {
            var run = (await this.RunAsync(Accepted.AddSeconds(i))) with { Request = new RunRequest(i == 0 ? "another" : reference, "bob") };
            await this.History.AcceptExecutionAsync(run);
            runs.Add(run);
        }

        // The executor doesn't know what the caller told.
        await this.History.BeginExecutionAsync(Begin(runs[1]) with { Request = null, StartedAt = Accepted.AddSeconds(1) });
        await this.History.EndExecutionAsync(runs[1].ExecutionId, ExecutionState.Completed, Accepted.AddSeconds(9));
        (await this.History.GetExecutionAsync(runs[1].ExecutionId))!.Request.Should().Be(new RunRequest(reference, "bob"));

        async Task<Guid[]> Find(Guid? workflow, params ExecutionState[] states)
            => (await this.History.FindExecutionsAsync(workflow, new ExecutionFilter(states, CorrelationId: reference), new Pagination(1, 10)))
                .Items.Select(r => r.ExecutionId).ToArray();

        (await Find(null)).Should().Equal(runs[2].ExecutionId, runs[1].ExecutionId);
        (await Find(runs[1].WorkflowId)).Should().Equal(runs[1].ExecutionId);
        (await Find(null, ExecutionState.Pending)).Should().Equal(runs[2].ExecutionId);
    }

    [Fact]
    public async Task A_list_has_everything_but_inputs_and_outputs()
    {
        var run = (await this.RunAsync()) with { Request = new RunRequest("ref", "bob") };
        await this.History.AcceptExecutionAsync(run);
        await this.History.BeginExecutionAsync(Begin(run));
        await this.History.EndExecutionAsync(run.ExecutionId, ExecutionState.Completed, Accepted.AddSeconds(5), outputs: new Dictionary<string, object?> { ["n.out"] = 1 });
        var known = (await this.History.GetExecutionAsync(run.ExecutionId))!;
        known.Inputs.Should().NotBeNull();
        known.Outputs.Should().NotBeNull();

        var listed = (await this.History.FindExecutionsAsync(run.WorkflowId, ExecutionFilter.None, new Pagination(1, 10))).Items.Single();

        listed.Should().Be(known with { Inputs = null, Outputs = null });
    }

    [Fact]
    public async Task Without_inputs_and_outputs_a_run_is_otherwise_the_same()
    {
        var runs = new List<ExecutionRecord>();
        for (var i = 0; i < 3; i++)
        {
            var run = (await this.RunAsync(Accepted.AddSeconds(i))) with { Request = new RunRequest($"ref {i}", "bob") };
            await this.History.AcceptExecutionAsync(run);
            await this.History.BeginExecutionAsync(Begin(run));
            runs.Add(run);
        }

        await this.History.EndExecutionAsync(runs[0].ExecutionId, ExecutionState.Completed, Accepted.AddSeconds(5), outputs: new Dictionary<string, object?> { ["n.out"] = 1 });
        await this.History.EndExecutionAsync(runs[1].ExecutionId, ExecutionState.Failed, Accepted.AddSeconds(6), "broken");
        var full = new List<ExecutionRecord>();
        foreach (var run in runs)
        {
            full.Add((await this.History.GetExecutionAsync(run.ExecutionId))!);
        }

        full.Should().OnlyContain(r => r.Inputs != null);
        full[0].Outputs.Should().NotBeNull();
        var expected = full.Select(r => r with { Inputs = null, Outputs = null }).ToList();

        (await Task.WhenAll(runs.Select(r => this.History.GetExecutionSummaryAsync(r.ExecutionId)))).Should().Equal(expected);
        (await this.History.GetExecutionSummaryAsync(Guid.NewGuid())).Should().BeNull();

        var several = await this.History.GetExecutionSummariesAsync(runs.Select(r => r.ExecutionId).Append(runs[0].ExecutionId).Append(Guid.NewGuid()).ToList());
        several.Should().HaveCount(3);
        runs.Select(r => several[r.ExecutionId]).Should().Equal(expected);
        (await this.History.GetExecutionSummariesAsync(Array.Empty<Guid>())).Should().BeEmpty();

        var running = await this.History.GetExecutionsInStateAsync(ExecutionState.Running, Accepted.AddDays(1), 1000);
        running.Single(r => r.ExecutionId == runs[2].ExecutionId).Should().Be(expected[2]);
    }

    [Fact]
    public async Task The_states_of_nodes_are_those_of_their_records()
    {
        var run = await this.AcceptAsync();
        for (var i = 5; i > 0; i--)
        {
            await this.History.RecordNodeExecutionAsync(new NodeExecutionRecord(
                run.ExecutionId,
                $"n{i % 2}",
                i == 3 ? NodeExecutionState.Failed : NodeExecutionState.Completed,
                Accepted.AddSeconds(i),
                i == 4 ? null : Accepted.AddSeconds(i + 1),
                Outputs: new Dictionary<string, object?> { ["out"] = i }));
        }

        var states = await this.History.GetNodeStatesAsync(run.ExecutionId);

        states.Should().Equal((await this.History.GetNodeExecutionsAsync(run.ExecutionId)).Select(n => new NodeState(n.NodeId, n.State, n.StartedAt, n.CompletedAt)));
        states.Should().HaveCount(5).And.Contain(new NodeState("n1", NodeExecutionState.Failed, Accepted.AddSeconds(3), Accepted.AddSeconds(4)));
        (await this.History.GetNodeStatesAsync(Guid.NewGuid())).Should().BeEmpty();
    }

    [Fact]
    public async Task Node_records_that_come_at_the_same_time_are_all_kept_as_they_are()
    {
        var run = await this.AcceptAsync();
        var records = Enumerable.Range(0, 250).Select(i => new NodeExecutionRecord(
            run.ExecutionId,
            $"n{i}",
            i % 2 == 0 ? NodeExecutionState.Completed : NodeExecutionState.Failed,
            Accepted.AddSeconds(i),
            Accepted.AddSeconds(i + 1),
            Inputs: i % 3 == 0 ? null : new Dictionary<string, object?> { ["in"] = $"it's {i} \\ \"größe\" 🌸" },
            Outputs: new Dictionary<string, object?> { ["out"] = i, ["none"] = null, ["long"] = new string('x', i * 40) },
            Error: i % 2 == 0 ? null : $"it's {i} " + new string('e', i * 40),
            Duration: TimeSpan.FromMilliseconds(i + 1),
            LoopId: i % 5 == 0 ? "loop" : null,
            LoopIteration: i % 5 == 0 ? i : null,
            Metadata: i % 7 == 0 ? new Dictionary<string, object?> { ["subGraphId"] = "body", ["branch"] = i } : null)).ToList();

        await Task.WhenAll(records.Select(r => Task.Run(() => this.History.RecordNodeExecutionAsync(r)))).WaitAsync(TimeSpan.FromSeconds(60));

        var saved = await this.History.GetNodeExecutionsAsync(run.ExecutionId);
        saved.OrderBy(r => r.StartedAt).Select(Text).Should().Equal(records.Select(Text));

        // A store may change the order of the keys.
        static string Text(NodeExecutionRecord r) => JsonSerializer.Serialize(
            r with { Outputs = Sorted(r.Outputs), Metadata = Sorted(r.Metadata) });

        static Dictionary<string, object?>? Sorted(IReadOnlyDictionary<string, object?>? map)
            => map?.OrderBy(m => m.Key, StringComparer.Ordinal).ToDictionary(m => m.Key, m => m.Value);
    }

    [Fact]
    public async Task A_node_record_that_is_refused_takes_no_other_along()
    {
        if (!this.RefusesARecordWithoutANode)
        {
            return;
        }

        var run = await this.AcceptAsync();
        var writes = Enumerable.Range(0, 60)
            .Select(i => new NodeExecutionRecord(run.ExecutionId, i % 20 == 7 ? null! : $"n{i}", NodeExecutionState.Completed, Accepted.AddSeconds(i)))
            .Select(r => Task.Run(() => this.History.RecordNodeExecutionAsync(r)))
            .ToArray();

        await Task.WhenAll(writes.Select(w => w.ContinueWith(_ => { }, TaskScheduler.Default))).WaitAsync(TimeSpan.FromSeconds(60));

        writes.Select((w, i) => (w.IsFaulted, i)).Where(w => w.IsFaulted).Select(w => w.i).Should().Equal(7, 27, 47);
        (await this.History.GetNodeExecutionsAsync(run.ExecutionId)).Should().HaveCount(57);
    }

    private static ExecutionRecord Begin(ExecutionRecord run) => run with
    {
        State = ExecutionState.Running,
        Inputs = new Dictionary<string, object?> { ["x"] = 1 },
        BeginToken = Guid.NewGuid(),
    };

    private async Task<ExecutionRecord> RunAsync(DateTimeOffset? at = null) => new(
        Guid.NewGuid(),
        await this.WorkflowAsync(),
        ExecutionState.Pending,
        at ?? Accepted,
        Inputs: new Dictionary<string, object?> { ["password"] = "hunter2" },
        TriggeredBy: "ann",
        WorkflowRevision: 3);

    private async Task<ExecutionRecord> AcceptAsync(DateTimeOffset? at = null)
    {
        var run = await this.RunAsync(at);
        (await this.History.AcceptExecutionAsync(run)).Should().BeTrue();
        return run;
    }
}
