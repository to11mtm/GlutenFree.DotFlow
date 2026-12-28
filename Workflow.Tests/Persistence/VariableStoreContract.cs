// <copyright file="VariableStoreContract.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LanguageExt;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Xunit;

/// <summary>What every variable store has to do. Run against SQLite here, and Postgres and NATS in the integration tests.</summary>
public abstract class VariableStoreContract
{
    protected abstract IPersistenceProvider Provider { get; }

    /// <summary>Gets a value indicating whether purging a workflow removes variables.</summary>
    protected virtual bool PurgesVariables => true;

    private IVariableStore Variables => this.Provider.Variables;

    [Theory]
    [InlineData(VariableScopeKind.Global)]
    [InlineData(VariableScopeKind.Workflow)]
    [InlineData(VariableScopeKind.Execution)]
    public async Task Of_writes_at_the_same_time_none_is_lost_and_each_has_its_own_version(VariableScopeKind kind)
    {
        const int Writers = 12;
        var scope = Scope(kind);
        for (var round = 0; round < 3; round++)
        {
            var name = NewName();

            await Task.WhenAll(Enumerable.Range(0, Writers).Select(i => Task.Run(() => this.Variables.SetVariableAsync(scope, name, i))));

            var history = await this.Variables.GetVariableHistoryAsync(scope, name);
            history.Select(v => v.Version).Should().Equal(Enumerable.Range(1, Writers));
            history.Select(v => v.Value!.ToString()).Should().BeEquivalentTo(Enumerable.Range(0, Writers).Select(i => i.ToString()));
            (await this.Variables.GetVariableAsync(scope, name))!.Value!.ToString().Should().Be(history[^1].Value!.ToString());
        }
    }

    [Fact]
    public async Task Versions_go_on_counting_when_there_are_many()
    {
        var scope = Scope(VariableScopeKind.Workflow);
        for (var i = 1; i <= 70; i++)
        {
            await this.Variables.SetVariableAsync(scope, "counter", i);
        }

        var latest = (await this.Variables.GetVariableAsync(scope, "counter"))!;
        (latest.Version, latest.Value!.ToString()).Should().Be((70, "70"));

        // A store may keep only the last ones, but these with their own numbers.
        var history = await this.Variables.GetVariableHistoryAsync(scope, "counter");
        history.Count.Should().BeGreaterThanOrEqualTo(64);
        history.Select(v => v.Version).Should().Equal(Enumerable.Range(70 - history.Count + 1, history.Count));
        history.Should().OnlyContain(v => v.Value!.ToString() == v.Version.ToString());
        (await this.Variables.GetVariableAsync(scope, "counter", 69))!.Value!.ToString().Should().Be("69");
    }

    [Theory]
    [InlineData(VariableScopeKind.Global)]
    [InlineData(VariableScopeKind.Workflow)]
    [InlineData(VariableScopeKind.Execution)]
    public async Task Of_all_variables_the_latest_values_are_read(VariableScopeKind kind)
    {
        var (scope, other) = (Scope(kind), Scope(VariableScopeKind.Workflow));
        var names = Enumerable.Range(0, 5).Select(_ => NewName()).ToArray();
        for (var i = 0; i < names.Length; i++)
        {
            for (var version = 0; version <= i; version++)
            {
                await this.Variables.SetVariableAsync(scope, names[i], $"{i} at {version}");
            }
        }

        await this.Variables.SetVariableAsync(scope, names[4], null);
        await this.Variables.SetVariableAsync(other, names[0], "of another scope");

        var all = await this.Variables.GetAllVariablesAsync(scope);

        names.Select(n => all[n]?.ToString()).Should().Equal("0 at 0", "1 at 1", "2 at 2", "3 at 3", null);
    }

    [Fact]
    public async Task Many_who_read_at_the_same_time_each_get_the_values_of_their_scope_as_last_saved()
    {
        var name = NewName();
        var scopes = Enumerable.Range(0, 20).Select(i => Scope(i % 2 == 0 ? VariableScopeKind.Workflow : VariableScopeKind.Execution)).Append(VariableScope.Global).ToArray();

        // Each changes its own scope and reads it, while all others do the same.
        await Task.WhenAll(scopes.Select((scope, i) => Task.Run(async () =>
        {
            for (var round = 0; round < 8; round++)
            {
                await this.Variables.SetVariableAsync(scope, name, $"{i} at {round}");
                var read = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => this.Variables.GetAllVariablesAsync(scope)));
                read.Select(all => all[name]!.ToString()).Should().OnlyContain(v => v == $"{i} at {round}");
            }
        }))).WaitAsync(TimeSpan.FromSeconds(60));

        (await this.Variables.GetAllVariablesAsync(Scope(VariableScopeKind.Workflow))).Should().BeEmpty();
    }

    [Theory]
    [InlineData(VariableScopeKind.Global)]
    [InlineData(VariableScopeKind.Workflow)]
    [InlineData(VariableScopeKind.Execution)]
    public async Task Several_are_set_like_one(VariableScopeKind kind)
    {
        var scope = Scope(kind);
        var names = new[] { NewName(), NewName() + " größe '変数'", NewName(), NewName() };
        await this.Variables.SetVariableAsync(scope, names[0], "old");
        await this.Variables.SetVariableAsync(scope, names[0], "older");

        await this.Variables.SetVariablesAsync(scope, new Dictionary<string, object?>
        {
            [names[0]] = "it's \\ \"new\" 🌸",
            [names[1]] = 12.5,
            [names[2]] = null,
            [names[3]] = new[] { 1, 2 },
            ["long"] = new string('x', 10_000),
        });
        await this.Variables.SetVariablesAsync(scope, new Dictionary<string, object?>());
        await this.Variables.SetVariablesAsync(scope, new Dictionary<string, object?> { [names[1]] = 13 });

        var entries = new List<VariableEntry>();
        foreach (var name in names)
        {
            entries.Add((await this.Variables.GetVariableAsync(scope, name))!);
        }

        entries.Select(e => e.Version).Should().Equal(3, 2, 1, 1);
        entries.Select(e => JsonSerializer.Serialize(e.Value)).Should().Equal(
            JsonSerializer.Serialize("it's \\ \"new\" 🌸"), "13", "null", "[1,2]");
        entries.Select(e => e.ValueTypeName).Should().Equal(typeof(string).FullName, typeof(int).FullName, "null", typeof(int[]).FullName);
        (await this.Variables.GetVariableHistoryAsync(scope, names[0])).Select(v => v.Version).Should().Equal(1, 2, 3);
        (await this.Variables.GetVariableAsync(scope, "long"))!.Value!.ToString().Should().Be(new string('x', 10_000));
    }

    [Fact]
    public async Task Several_set_by_many_at_the_same_time_get_versions_of_their_own_and_block_nobody()
    {
        const int Writers = 12;
        var scope = Scope(VariableScopeKind.Workflow);
        var names = Enumerable.Range(0, 6).Select(i => $"v{i}").ToArray();

        // Each in another order, and some one by one.
        await Task.WhenAll(Enumerable.Range(0, Writers).Select(w => Task.Run(async () =>
        {
            var mine = names.OrderBy(n => HashCode.Combine(n, w)).ToArray();
            if (w % 4 == 0)
            {
                foreach (var name in mine)
                {
                    await this.Variables.SetVariableAsync(scope, name, w);
                }
            }
            else
            {
                await this.Variables.SetVariablesAsync(scope, mine.ToDictionary(n => n, _ => (object?)w));
            }
        }))).WaitAsync(TimeSpan.FromSeconds(60));

        foreach (var name in names)
        {
            var history = await this.Variables.GetVariableHistoryAsync(scope, name);
            history.Select(v => v.Version).Should().Equal(Enumerable.Range(1, Writers));
            history.Select(v => v.Value!.ToString()).Should().BeEquivalentTo(Enumerable.Range(0, Writers).Select(i => i.ToString()));
        }
    }

    [Fact]
    public async Task A_deleted_variable_starts_again()
    {
        var scope = Scope(VariableScopeKind.Workflow);
        await this.Variables.SetVariableAsync(scope, "x", "old");
        await this.Variables.SetVariableAsync(scope, "x", "older");
        (await this.Variables.DeleteVariableAsync(scope, "x")).Should().BeTrue();

        await this.Variables.SetVariableAsync(scope, "x", "new");

        var only = (await this.Variables.GetVariableHistoryAsync(scope, "x")).Should().ContainSingle().Subject;
        (only.Version, only.Value!.ToString()).Should().Be((1, "new"));
    }

    [Theory]
    [InlineData(VariableScopeKind.Global)]
    [InlineData(VariableScopeKind.Workflow)]
    [InlineData(VariableScopeKind.Execution)]
    public async Task A_replaced_variable_has_only_its_new_value(VariableScopeKind kind)
    {
        var scope = Scope(kind);
        var (name, other, missing) = (NewName() + " größe '変数'", NewName(), NewName());
        foreach (var value in new[] { "a", "b", "c" })
        {
            await this.Variables.SetVariableAsync(scope, name, value);
            await this.Variables.SetVariableAsync(scope, other, value);
        }

        // The second one is a repeated call, the third one has no value.
        foreach (var value in new[] { "new", "new", null })
        {
            await this.Variables.ReplaceVariableAsync(scope, name, value);

            var only = (await this.Variables.GetVariableHistoryAsync(scope, name)).Should().ContainSingle().Subject;
            (only.Version, only.Value?.ToString(), only.ValueTypeName).Should().Be((1, value, value is null ? "null" : typeof(string).FullName));
            (await this.Variables.GetVariableAsync(scope, name))!.Value?.ToString().Should().Be(value);
            (await this.Variables.GetAllVariablesAsync(scope))[name]?.ToString().Should().Be(value);
            (await this.Variables.GetVariableAsync(scope, name, 2)).Should().BeNull();
            (await this.Variables.GetVariableAsync(scope, name, 3)).Should().BeNull();
        }

        // It goes on like any other variable, others keep their versions, and one that isn't there is set.
        await this.Variables.SetVariableAsync(scope, name, "next");
        (await this.Variables.GetVariableHistoryAsync(scope, name)).Select(v => (v.Version, v.Value?.ToString())).Should().Equal((1, null), (2, "next"));
        (await this.Variables.GetVariableHistoryAsync(scope, other)).Should().HaveCount(3);
        await this.Variables.ReplaceVariableAsync(scope, missing, 5);
        (await this.Variables.GetVariableHistoryAsync(scope, missing)).Should().ContainSingle().Which.Value!.ToString().Should().Be("5");
    }

    [Theory]
    [InlineData(VariableScopeKind.Global)]
    [InlineData(VariableScopeKind.Workflow)]
    public async Task Who_reads_while_a_variable_is_replaced_never_misses_it(VariableScopeKind kind)
    {
        var scope = Scope(kind);
        var name = NewName();
        await this.Variables.ReplaceVariableAsync(scope, name, 0);
        using var done = new CancellationTokenSource();

        async Task<(int Reads, int Missing)> ReadAsync(Func<Task<object?>> read)
        {
            var (reads, missing, last) = (0, 0, 0);
            while (!done.IsCancellationRequested || reads == 0)
            {
                reads++;
                if (await read() is not { } value)
                {
                    missing++;
                    continue;
                }

                var now = int.Parse(value.ToString()!, System.Globalization.CultureInfo.InvariantCulture);
                now.Should().BeGreaterThanOrEqualTo(last, "a value that was replaced must not come back");
                last = now;
            }

            return (reads, missing);
        }

        var one = Task.Run(() => ReadAsync(async () => (await this.Variables.GetVariableAsync(scope, name))?.Value));
        var all = Task.Run(() => ReadAsync(async () => (await this.Variables.GetAllVariablesAsync(scope)).GetValueOrDefault(name)));
        var history = Task.Run(() => ReadAsync(async () => (await this.Variables.GetVariableHistoryAsync(scope, name)).LastOrDefault()?.Value));
        try
        {
            for (var i = 1; i <= 300; i++)
            {
                await this.Variables.ReplaceVariableAsync(scope, name, i);
            }
        }
        finally
        {
            await done.CancelAsync();
        }

        (await one).Missing.Should().Be(0, "it was read by name {0} times", (await one).Reads);
        (await all).Missing.Should().Be(0, "all variables were read {0} times", (await all).Reads);
        (await history).Missing.Should().Be(0, "its history was read {0} times", (await history).Reads);
        (await this.Variables.GetVariableHistoryAsync(scope, name)).Should().ContainSingle().Which.Value!.ToString().Should().Be("300");
    }

    [Theory]
    [InlineData(VariableScopeKind.Global)]
    [InlineData(VariableScopeKind.Workflow)]
    public async Task Of_replacements_and_writes_at_the_same_time_nothing_from_before_the_last_replacement_stays(VariableScopeKind kind)
    {
        const int Writers = 12;
        var scope = Scope(kind);
        for (var round = 0; round < 3; round++)
        {
            var name = NewName();
            await this.Variables.SetVariableAsync(scope, name, "old");
            await this.Variables.SetVariableAsync(scope, name, "older");

            await Task.WhenAll(Enumerable.Range(0, Writers).Select(i => Task.Run(() => i % 2 == 0
                ? this.Variables.ReplaceVariableAsync(scope, name, $"replaced {i}")
                : this.Variables.SetVariableAsync(scope, name, $"set {i}")))).WaitAsync(TimeSpan.FromSeconds(60));

            var history = await this.Variables.GetVariableHistoryAsync(scope, name);
            history.Select(v => v.Version).Should().Equal(Enumerable.Range(1, history.Count));
            history[0].Value!.ToString().Should().StartWith("replaced");
            history.Skip(1).Should().NotContain(v => !v.Value!.ToString()!.StartsWith("set"));
        }
    }

    [Theory]
    [InlineData("plain_name-1")]
    [InlineData("with a space")]
    [InlineData("größe")]
    [InlineData("変数 🌸")]
    [InlineData("a.b")]
    [InlineData(".a..b.")]
    [InlineData("a=b")]
    [InlineData("a=3Db=FF")]
    [InlineData("50% *>/\\\"")]
    public async Task A_name_can_have_any_characters(string name)
    {
        foreach (var kind in Enum.GetValues<VariableScopeKind>())
        {
            var scope = Scope(kind);

            await this.Variables.SetVariableAsync(scope, name, "yes");

            (await this.Variables.GetVariableAsync(scope, name))!.Value!.ToString().Should().Be("yes");
            (await this.Variables.GetVariableHistoryAsync(scope, name)).Should().ContainSingle().Which.Name.Should().Be(name);
            (await this.Variables.GetAllVariablesAsync(scope)).Should().ContainKey(name);
            (await this.Variables.DeleteVariableAsync(scope, name)).Should().BeTrue();
            (await this.Variables.GetAllVariablesAsync(scope)).Should().NotContainKey(name);
        }
    }

    [Fact]
    public async Task Purging_a_workflow_removes_its_variables_and_those_of_its_runs_and_no_others()
    {
        var name = NewName();
        var (purged, purgedRun) = await this.WorkflowWithRunAsync();
        var (kept, keptRun) = await this.WorkflowWithRunAsync();
        var gone = new[] { VariableScope.ForWorkflow(purged), VariableScope.ForExecution(purgedRun) };
        var stay = new[] { VariableScope.Global, VariableScope.ForWorkflow(kept), VariableScope.ForExecution(keptRun) };
        foreach (var scope in gone.Concat(stay))
        {
            await this.Variables.SetVariableAsync(scope, name, "x");
        }

        (await this.Provider.Workflows.PurgeAsync(purged, null)).Should().BeTrue();

        foreach (var scope in gone)
        {
            (await this.Variables.GetVariableAsync(scope, name) is null).Should().Be(this.PurgesVariables, "of the {0} scope", scope.Kind);
        }

        foreach (var scope in stay)
        {
            (await this.Variables.GetVariableAsync(scope, name)).Should().NotBeNull();
        }
    }

    private static string NewName() => $"v{Guid.NewGuid():N}";

    private static VariableScope Scope(VariableScopeKind kind) => kind switch
    {
        VariableScopeKind.Global => VariableScope.Global,
        VariableScopeKind.Workflow => VariableScope.ForWorkflow(Guid.NewGuid()),
        _ => VariableScope.ForExecution(Guid.NewGuid()),
    };

    private async Task<(Guid Workflow, Guid Run)> WorkflowWithRunAsync()
    {
        var workflow = await this.Provider.Workflows.CreateAsync(new WorkflowDefinition(
            Guid.Empty,
            "variables",
            null,
            new Version(1, 0, 0),
            Arr<NodeDefinition>.Empty,
            Arr<ConnectionDefinition>.Empty,
            HashMap<string, VariableDefinition>.Empty));
        var run = await this.Provider.ExecutionHistory.CreateExecutionAsync(
            new ExecutionRecord(Guid.NewGuid(), workflow, ExecutionState.Completed, DateTimeOffset.UtcNow));
        return (workflow, run);
    }
}
