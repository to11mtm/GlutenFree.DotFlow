// <copyright file="PostgresRoundTripTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LanguageExt;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Xunit;

/// <summary>
/// How many commands some calls send to Postgres. It must not grow with the number of rows: with a database that isn't on the same
/// machine, each one costs a round trip. BEGIN and COMMIT aren't counted.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresRoundTripTests : IClassFixture<ExecutionRecordPostgres>
{
    private readonly IPersistenceProvider provider;

    public PostgresRoundTripTests(ExecutionRecordPostgres server) => this.provider = server.Provider;

    [Fact]
    public async Task Reading_and_writing_variables()
    {
        var scope = VariableScope.ForWorkflow(Guid.NewGuid());
        var values = Enumerable.Range(0, 30).ToDictionary(i => $"v{i}", i => (object?)i);

        (await CommandsAsync(() => this.provider.Variables.SetVariablesAsync(scope, values))).Should().Be(1, "the locks and the rows go together");
        (await CommandsAsync(() => this.provider.Variables.SetVariableAsync(scope, "v0", "again"))).Should().Be(1);
        (await CommandsAsync(() => this.provider.Variables.ReplaceVariableAsync(scope, "v1", "new"))).Should().Be(3, "lock, delete, row");
        (await CommandsAsync(() => this.provider.Variables.GetAllVariablesAsync(scope))).Should().Be(1);
    }

    [Fact]
    public async Task More_variables_than_one_statement_takes_are_saved_together()
    {
        var scope = VariableScope.ForWorkflow(Guid.NewGuid());
        var values = Enumerable.Range(0, 2_500).ToDictionary(i => $"v{i}", i => (object?)i);

        (await CommandsAsync(() => this.provider.Variables.SetVariablesAsync(scope, values))).Should().Be(1);

        var saved = await this.provider.Variables.GetAllVariablesAsync(scope);
        saved.ToDictionary(v => v.Key, v => v.Value!.ToString()).Should().Equal(values.ToDictionary(v => v.Key, v => v.Value!.ToString()));

        // One that is refused in the last statement takes the others along.
        var other = VariableScope.ForWorkflow(Guid.NewGuid());
        values["v2499"] = "a \0 in jsonb";
        await this.provider.Variables.Invoking(v => v.SetVariablesAsync(other, values)).Should().ThrowAsync<Npgsql.PostgresException>();
        (await this.provider.Variables.GetAllVariablesAsync(other)).Should().BeEmpty();
    }

    [Fact]
    public async Task Taking_a_lock()
    {
        var name = $"lock-{Guid.NewGuid():N}";
        ILockLease? lease = null;

        (await CommandsAsync(async () => lease = await this.provider.Locks!.TryAcquireAsync(name, TimeSpan.FromMinutes(5)))).Should().Be(2, "nobody has had it yet");
        await lease!.ReleaseAsync();
        (await CommandsAsync(async () => lease = await this.provider.Locks!.TryAcquireAsync(name, TimeSpan.FromMinutes(5)))).Should().Be(1);
        lease!.FencingToken.Should().Be(2);
    }

    [Fact]
    public async Task Several_variables_are_saved_all_or_none()
    {
        var scope = VariableScope.ForWorkflow(Guid.NewGuid());

        var save = () => this.provider.Variables.SetVariablesAsync(scope, new Dictionary<string, object?> { ["good"] = 1, ["bad"] = "a \0 in jsonb" });

        await save.Should().ThrowAsync<Npgsql.PostgresException>();
        (await this.provider.Variables.GetAllVariablesAsync(scope)).Should().BeEmpty();
    }

    [Fact]
    public async Task Runs_that_start_at_the_same_time_share_what_they_read()
    {
        var ids = new List<Guid>();
        for (var i = 0; i < 100; i++)
        {
            ids.Add(await this.WorkflowAsync($"w{i}"));
            await this.provider.Variables.SetVariableAsync(VariableScope.ForWorkflow(ids[i]), "v", i);
        }

        await this.provider.Variables.SetVariableAsync(VariableScope.Global, "shared", "g");

        WorkflowDefinition?[] workflows = Array.Empty<WorkflowDefinition?>();
        (await CommandsAsync(async () => workflows = await Task.WhenAll(ids.Concat(ids).Select(id => this.provider.Workflows.GetByIdAsync(id)))))
            .Should().BeLessThan(40, "200 calls");
        workflows.Select(w => w!.Name).Should().Equal(Enumerable.Range(0, 200).Select(i => $"w{i % 100}"));

        IReadOnlyDictionary<string, object?>[] variables = Array.Empty<IReadOnlyDictionary<string, object?>>();
        (await CommandsAsync(async () => variables = await Task.WhenAll(
            ids.SelectMany(id => new[] { VariableScope.Global, VariableScope.ForWorkflow(id) }).Select(s => this.provider.Variables.GetAllVariablesAsync(s)))))
            .Should().BeLessThan(40, "200 calls");
        for (var i = 0; i < 100; i++)
        {
            variables[2 * i]["shared"]!.ToString().Should().Be("g");
            variables[(2 * i) + 1].Should().ContainSingle().Which.Value!.ToString().Should().Be(i.ToString());
        }
    }

    [Fact]
    public async Task Runs_that_are_only_looked_at_share_what_they_read()
    {
        var workflow = Guid.NewGuid();
        var ids = new List<Guid>();
        for (var i = 0; i < 100; i++)
        {
            ids.Add(await this.RunAsync(workflow, null));
        }

        ExecutionRecord?[] runs = Array.Empty<ExecutionRecord?>();
        (await CommandsAsync(async () => runs = await Task.WhenAll(ids.Select(id => this.provider.ExecutionHistory.GetExecutionSummaryAsync(id)))))
            .Should().BeLessThan(30, "100 calls");
        runs.Select(r => r!.ExecutionId).Should().Equal(ids);

        (await CommandsAsync(() => this.provider.ExecutionHistory.GetExecutionSummariesAsync(ids))).Should().Be(1);
    }

    [Fact]
    public async Task A_workflow_that_cannot_be_read_fails_nobody_else()
    {
        var ids = new List<Guid>();
        for (var i = 0; i < 40; i++)
        {
            ids.Add(await this.WorkflowAsync($"w{i}"));
        }

        await using (var connection = new Npgsql.NpgsqlConnection(((Workflow.Persistence.Postgres.PostgresPersistenceProvider)this.provider).ConnectionString))
        {
            await connection.OpenAsync();
            await using var spoil = connection.CreateCommand();
            spoil.CommandText = "UPDATE workflows SET definition = '\"no workflow\"' WHERE id = $1";
            spoil.Parameters.Add(new Npgsql.NpgsqlParameter { Value = ids[30] });
            await spoil.ExecuteNonQueryAsync();
        }

        var calls = ids.Select(id => this.provider.Workflows.GetByIdAsync(id)).ToArray();

        await calls[30].Invoking(c => c).Should().ThrowAsync<System.Text.Json.JsonException>();
        (await Task.WhenAll(calls.Where((_, i) => i != 30))).Should().OnlyContain(w => w != null);
    }

    [Fact]
    public async Task Taking_notices_and_ending_runs()
    {
        var endpoint = $"e{Guid.NewGuid():N}";
        for (var i = 0; i < 12; i++)
        {
            var run = await this.RunAsync(Guid.NewGuid(), endpoint);
            (await CommandsAsync(() => this.provider.ExecutionHistory.EndExecutionAsync(run, ExecutionState.Completed, DateTimeOffset.UtcNow)))
                .Should().Be(4, "the end, the waits, the owner, the notice");
        }

        var silent = await this.RunAsync(Guid.NewGuid(), null);
        (await CommandsAsync(() => this.provider.ExecutionHistory.EndExecutionAsync(silent, ExecutionState.Completed, DateTimeOffset.UtcNow))).Should().Be(3);

        IReadOnlyList<CompletionNotice> taken = Array.Empty<CompletionNotice>();
        var now = DateTimeOffset.UtcNow.AddSeconds(1);
        (await CommandsAsync(async () => taken = await this.provider.CompletionNotices!.TakeDueAsync(endpoint, now, TimeSpan.FromMinutes(1), 10))).Should().Be(1);
        taken.Should().HaveCount(10);
        (await this.provider.CompletionNotices!.TakeDueAsync(endpoint, now, TimeSpan.FromMinutes(1), 10)).Should().HaveCount(2);
    }

    [Fact]
    public async Task Purging_a_workflow()
    {
        var counts = new List<int>();
        foreach (var runs in new[] { 1, 25 })
        {
            var workflow = await this.WorkflowAsync("purged");
            var ids = new List<Guid>();
            for (var i = 0; i < runs; i++)
            {
                ids.Add(await this.RunAsync(workflow, null));
                await this.provider.ExecutionHistory.RecordNodeExecutionAsync(new NodeExecutionRecord(ids[i], "n", NodeExecutionState.Completed, DateTimeOffset.UtcNow));
            }

            counts.Add(await CommandsAsync(() => this.provider.Workflows.PurgeAsync(workflow, null)));

            foreach (var id in ids)
            {
                (await this.provider.ExecutionHistory.GetExecutionAsync(id)).Should().BeNull();
                (await this.provider.ExecutionHistory.GetNodeExecutionsAsync(id)).Should().BeEmpty();
            }
        }

        counts[1].Should().Be(counts[0]);
    }

    [Fact]
    public async Task Node_records_at_the_same_time_share_statements()
    {
        var run = await this.RunAsync(Guid.NewGuid(), null);

        var commands = await CommandsAsync(() => Task.WhenAll(Enumerable.Range(0, 400).Select(i => this.provider.ExecutionHistory.RecordNodeExecutionAsync(
            new NodeExecutionRecord(run, $"n{i}", NodeExecutionState.Completed, DateTimeOffset.UtcNow)))));

        commands.Should().BeLessThan(100);
        (await this.provider.ExecutionHistory.GetNodeExecutionsAsync(run)).Should().HaveCount(400);
    }

    // Npgsql reports each command as an activity. Those of this call have its trace id, so tests that run meanwhile don't count.
    private static async Task<int> CommandsAsync(Func<Task> call)
    {
        var count = 0;
        using var source = new ActivitySource($"round trips {Guid.NewGuid():N}");
        ActivityTraceId trace = default;
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "Npgsql" || s == source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = a =>
            {
                if (a.Source.Name == "Npgsql" && a.TraceId == trace && a.GetTagItem("db.statement") is not null)
                {
                    Interlocked.Increment(ref count);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        using (var activity = source.StartActivity("call")!)
        {
            trace = activity.TraceId;
            await call();
        }

        return count;
    }

    private Task<Guid> WorkflowAsync(string name) => this.provider.Workflows.CreateAsync(new WorkflowDefinition(
        Guid.Empty, name, null, new Version(1, 0), Arr<NodeDefinition>.Empty, Arr<ConnectionDefinition>.Empty, HashMap<string, VariableDefinition>.Empty));

    private Task<Guid> RunAsync(Guid workflow, string? callback) => this.provider.ExecutionHistory.CreateExecutionAsync(new ExecutionRecord(
        Guid.NewGuid(), workflow, ExecutionState.Running, DateTimeOffset.UtcNow, Request: new RunRequest(Callback: callback)));
}
