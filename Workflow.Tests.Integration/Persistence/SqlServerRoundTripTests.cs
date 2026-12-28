// <copyright file="SqlServerRoundTripTests.cs" company="GlutenFree">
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
using Microsoft.Data.SqlClient;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Xunit;

/// <summary>
/// How many commands some calls send to SQL Server. It must not grow with the number of rows: with a database that isn't on the same
/// machine, each one costs a round trip. BEGIN and COMMIT aren't counted.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SqlServerRoundTripTests : IClassFixture<SqlServerWithText>
{
    private static readonly AsyncLocal<Counter?> Current = new();

    // Once, because the driver's listener keeps every observer it was given.
    static SqlServerRoundTripTests() => DiagnosticListener.AllListeners.Subscribe(new Commands());

    private readonly SqlServerWithText server;
    private readonly IPersistenceProvider provider;

    public SqlServerRoundTripTests(SqlServerWithText server) => (this.server, this.provider) = (server, server.Provider);

    [Fact]
    public async Task Reading_and_writing_variables()
    {
        var scope = VariableScope.ForWorkflow(Guid.NewGuid());
        var values = Enumerable.Range(0, 30).ToDictionary(i => $"v{i}", i => (object?)i);

        (await CommandsAsync(() => this.provider.Variables.SetVariablesAsync(scope, values))).Should().Be(3, "locks, versions, rows");
        (await CommandsAsync(() => this.provider.Variables.GetAllVariablesAsync(scope))).Should().Be(1);
    }

    [Fact]
    public async Task Several_variables_are_saved_all_or_none()
    {
        var scope = VariableScope.ForWorkflow(Guid.NewGuid());

        var save = () => this.provider.Variables.SetVariablesAsync(scope, new Dictionary<string, object?> { ["good"] = 1, [new string('b', 501)] = "a name that is too long" });

        await save.Should().ThrowAsync<SqlException>();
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

        // More than a statement can have parameters, some twice and some that don't exist.
        var many = await this.provider.ExecutionHistory.GetExecutionSummariesAsync(ids.Concat(ids).Concat(Enumerable.Range(0, 3000).Select(_ => Guid.NewGuid())).ToList());
        many.Keys.Should().BeEquivalentTo(ids);
    }

    [Fact]
    public async Task A_workflow_that_cannot_be_read_fails_nobody_else()
    {
        var ids = new List<Guid>();
        for (var i = 0; i < 40; i++)
        {
            ids.Add(await this.WorkflowAsync($"w{i}"));
        }

        await this.server.ExecuteAsync($"UPDATE workflows SET definition = '\"no workflow\"' WHERE id = '{ids[30]}'");

        var calls = ids.Select(id => this.provider.Workflows.GetByIdAsync(id)).ToArray();

        await calls[30].Invoking(c => c).Should().ThrowAsync<System.Text.Json.JsonException>();
        (await Task.WhenAll(calls.Where((_, i) => i != 30))).Should().OnlyContain(w => w != null);
    }

    /// <summary>
    /// Where reading waits for writing: many locked rows hold up only those who want them. More rows than the queue has readers, or this proves nothing.
    /// </summary>
    [Fact]
    public async Task Rows_that_somebody_is_changing_hold_up_nobody_else()
    {
        var ids = new List<Guid>();
        for (var i = 0; i < 60; i++)
        {
            ids.Add(await this.WorkflowAsync($"w{i}"));
            await this.provider.Variables.SetVariableAsync(VariableScope.ForWorkflow(ids[i]), "v", i);
        }

        await using var other = new SqlConnection(this.server.ConnectionString);
        await other.OpenAsync();
        await using var change = (SqlTransaction)await other.BeginTransactionAsync();
        await using (var command = other.CreateCommand())
        {
            command.Transaction = change;
            command.CommandText = string.Join(' ', ids.Take(20).Select(id => $"UPDATE workflows SET name = 'new' WHERE id = '{id}'; UPDATE variables SET value = '\"new\"' WHERE scope_id = '{id}';"));
            await command.ExecuteNonQueryAsync();
        }

        var workflows = ids.Select(id => this.provider.Workflows.GetByIdAsync(id)).ToArray();
        var variables = ids.Select(id => this.provider.Variables.GetAllVariablesAsync(VariableScope.ForWorkflow(id))).ToArray();

        (await Task.WhenAll(workflows.Skip(20)).WaitAsync(TimeSpan.FromSeconds(10))).Should().OnlyContain(w => w != null);
        (await Task.WhenAll(variables.Skip(20)).WaitAsync(TimeSpan.FromSeconds(10))).Should().OnlyContain(v => v.Count == 1);
        workflows.Take(20).Concat<Task>(variables.Take(20)).Should().OnlyContain(t => !t.IsCompleted, "they wait for what is being saved");

        await change.CommitAsync();
        (await Task.WhenAll(variables.Take(20)).WaitAsync(TimeSpan.FromSeconds(10))).Select(v => v["v"]!.ToString()).Should().OnlyContain(v => v == "new");
        (await Task.WhenAll(workflows).WaitAsync(TimeSpan.FromSeconds(10))).Should().OnlyContain(w => w != null);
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
            var workflow = await this.provider.Workflows.CreateAsync(new WorkflowDefinition(
                Guid.Empty, "purged", null, new Version(1, 0), Arr<NodeDefinition>.Empty, Arr<ConnectionDefinition>.Empty, HashMap<string, VariableDefinition>.Empty));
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

    // The driver reports each command. Those of this call run in its async context, so tests that run meanwhile don't count.
    private static async Task<int> CommandsAsync(Func<Task> call)
    {
        var counter = new Counter();
        Current.Value = counter;
        await call();
        Current.Value = null;
        return counter.Count;
    }

    private Task<Guid> WorkflowAsync(string name) => this.provider.Workflows.CreateAsync(new WorkflowDefinition(
        Guid.Empty, name, null, new Version(1, 0), Arr<NodeDefinition>.Empty, Arr<ConnectionDefinition>.Empty, HashMap<string, VariableDefinition>.Empty));

    private Task<Guid> RunAsync(Guid workflow, string? callback) => this.provider.ExecutionHistory.CreateExecutionAsync(new ExecutionRecord(
        Guid.NewGuid(), workflow, ExecutionState.Running, DateTimeOffset.UtcNow, Request: new RunRequest(Callback: callback)));

    private sealed class Counter
    {
        public int Count;
    }

    private sealed class Commands : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
    {
        public void OnNext(DiagnosticListener source)
        {
            if (source.Name == "SqlClientDiagnosticListener")
            {
                source.Subscribe(this);
            }
        }

        public void OnNext(KeyValuePair<string, object?> what)
        {
            if (what.Key == "Microsoft.Data.SqlClient.WriteCommandBefore" && Current.Value is { } counter)
            {
                Interlocked.Increment(ref counter.Count);
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }
}
