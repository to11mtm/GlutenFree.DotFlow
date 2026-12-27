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

    private readonly IPersistenceProvider provider;

    public SqlServerRoundTripTests(SqlServerWithText server) => this.provider = server.Provider;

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
