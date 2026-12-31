// <copyright file="SqlServerSpecificTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using System.Text;
using System.Text.Json;
using FluentAssertions;
using LanguageExt;
using LinqToDB.Data;
using Microsoft.Data.SqlClient;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.SqlServer;
using Workflow.Persistence.SqlServer.Data;
using Xunit;

/// <summary>What is different in SQL Server, or could go wrong only there.</summary>
public abstract class SqlServerSpecificTests<T>(T database) : IClassFixture<T>
    where T : SqlServerDatabase
{
    /// <summary>Gets a value indicating whether lists of names have the server's own type for JSON.</summary>
    protected abstract bool HasJsonType { get; }

    private IPersistenceProvider Provider => database.Provider;

    [Fact]
    public async Task Servers_that_start_together_on_an_empty_database_all_succeed()
    {
        var empty = await database.NewDatabaseAsync();

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => SqlServerMigrationRunner.RunMigrationsAsync(empty))));

        (await SqlServerDatabase.ScalarAsync(empty, "SELECT COUNT(*) - COUNT(DISTINCT Version) FROM VersionInfo")).Should().Be(0, "each migration is applied once");
        for (var left = (int)(await SqlServerDatabase.ScalarAsync(empty, "SELECT COUNT(*) FROM VersionInfo"))!; left > 0; left--)
        {
            await SqlServerMigrationRunner.RollbackLastMigrationAsync(empty);
        }

        (await SqlServerDatabase.ScalarAsync(empty, "SELECT COUNT(*) FROM sys.tables")).Should().Be(0);
    }

    [Fact]
    public async Task Only_lists_of_names_have_the_servers_json_type()
    {
        const string Json = "SELECT STRING_AGG(o.name + '.' + c.name, ' ') WITHIN GROUP (ORDER BY o.name) FROM sys.columns c "
            + "JOIN sys.tables o ON o.object_id = c.object_id JOIN sys.types t ON t.user_type_id = c.user_type_id WHERE t.name = 'json'";
        var expected = this.HasJsonType ? "table_catalog.columns webhook_registrations.allowed_methods workflows.tags" : (object)DBNull.Value;

        (await database.ScalarAsync(Json)).Should().Be(expected);

        var chosen = await database.NewDatabaseAsync();
        await new SqlServerPersistenceProvider(chosen, SqlServerRelease.Sql2019).InitializeAsync();
        (await SqlServerDatabase.ScalarAsync(chosen, Json)).Should().Be(DBNull.Value, "2019 has no such type");
    }

    [Fact]
    public async Task Every_text_column_tells_cases_apart_whatever_the_collation_of_the_server()
        => (await database.ScalarAsync(
            "SELECT STRING_AGG(OBJECT_NAME(object_id) + '.' + name, ' ') FROM sys.columns WHERE collation_name <> 'Latin1_General_100_BIN2' "
            + "AND OBJECT_NAME(object_id) IN (SELECT name FROM sys.tables WHERE name <> 'VersionInfo') AND system_type_id <> 244"))
            .Should().Be(DBNull.Value);

    [Fact]
    public async Task Whether_reads_wait_for_writes_is_known_and_not_changed()
    {
        var off = await database.ScalarAsync("SELECT is_read_committed_snapshot_on FROM sys.databases WHERE database_id = DB_ID()") is false;

        database.Provider.ReadsWaitForWrites.Should().Be(off).And.Be(!this.HasJsonType, "that is how the two databases are set up");
    }

    [Fact]
    public async Task Names_that_only_differ_in_case_or_emoji_are_different()
    {
        var scope = VariableScope.ForWorkflow(Guid.NewGuid());
        var names = new[] { "x", "X", "🌸", "🍕", "e", "é", string.Empty };

        await this.Provider.Variables.SetVariablesAsync(scope, names.ToDictionary(n => n, n => (object?)$"<{n}>"));

        foreach (var name in names)
        {
            (await this.Provider.Variables.GetVariableAsync(scope, name))!.Value!.ToString().Should().Be($"<{name}>");
        }
    }

    [Fact]
    public async Task A_name_that_ends_with_a_space_is_refused_and_finds_nothing()
    {
        var scope = VariableScope.ForWorkflow(Guid.NewGuid());
        var (variables, blobs, webhooks) = (this.Provider.Variables, this.Provider.Blobs!, this.Provider.Webhooks!);
        await variables.SetVariableAsync(scope, "a", 1);
        await blobs.PutAsync("a", new MemoryStream(new byte[] { 1 }));
        await webhooks.RegisterAsync(WebhookRegistration.Create("a", Guid.NewGuid()));

        foreach (var write in new Func<Task>[]
        {
            () => variables.SetVariableAsync(scope, "a ", 2),
            () => variables.SetVariablesAsync(scope, new Dictionary<string, object?> { ["b"] = 1, ["a "] = 2 }),
            () => blobs.PutAsync("a ", new MemoryStream()),
            () => webhooks.RegisterAsync(WebhookRegistration.Create("a ", Guid.NewGuid())),
            () => this.Provider.RunWaits!.SignalAsync(Guid.NewGuid(), "a ", new byte[] { 1 }, Answerer.ByAddress, DateTimeOffset.UtcNow),
        })
        {
            await write.Should().ThrowAsync<ArgumentException>().WithMessage("*ends with a space*");
        }

        (await variables.GetVariableAsync(scope, "a ")).Should().BeNull();
        (await variables.GetVariableHistoryAsync(scope, "a ")).Should().BeEmpty();
        (await variables.DeleteVariableAsync(scope, "a ")).Should().BeFalse();
        (await blobs.GetAsync("a ")).Should().BeNull();
        (await blobs.ExistsAsync("a ")).Should().BeFalse();
        (await blobs.DeleteAsync("a ")).Should().BeFalse();
        (await webhooks.GetAsync("a ")).Should().BeNull();
        (await webhooks.DeleteAsync("a ")).Should().BeFalse();
        (await variables.GetAllVariablesAsync(scope)).Should().ContainSingle();
        (await blobs.ExistsAsync("a")).Should().BeTrue();
    }

    [Fact]
    public async Task A_text_that_is_too_long_is_refused_and_not_cut()
    {
        var scope = VariableScope.ForWorkflow(Guid.NewGuid());
        var longest = new string('n', 500);
        await this.Provider.Variables.SetVariableAsync(scope, longest, 1);
        (await this.Provider.Variables.GetVariableAsync(scope, longest)).Should().NotBeNull();
        await this.Provider.Blobs!.PutAsync(new string('k', 450), new MemoryStream());

        var name = () => this.Provider.Variables.SetVariableAsync(scope, longest + "n", 1);
        var key = () => this.Provider.Blobs!.PutAsync(new string('k', 451), new MemoryStream());

        await name.Should().ThrowAsync<SqlException>();
        await key.Should().ThrowAsync<SqlException>();
    }

    [Fact]
    public async Task First_writes_of_one_blob_at_the_same_time_all_succeed_and_one_is_kept()
    {
        for (var round = 0; round < 20; round++)
        {
            var key = $"race-{round}";
            await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() => this.Provider.Blobs!.PutAsync(key, new MemoryStream(Encoding.UTF8.GetBytes($"content {i}"))))));

            using var reader = new StreamReader((await this.Provider.Blobs!.GetAsync(key))!);
            (await reader.ReadToEndAsync()).Should().StartWith("content ");
        }
    }

    [Fact]
    public async Task Every_key_is_the_order_of_its_table()
        => (await database.ScalarAsync("SELECT STRING_AGG(name, ' ') FROM sys.key_constraints WHERE type = 'PK' AND unique_index_id <> 1"))
            .Should().Be(DBNull.Value, "MERGE would lock whole tables, see MergeHint");

    [Fact]
    public async Task Writing_over_a_blob_keeps_when_it_was_created()
    {
        const string Row = "SELECT CONCAT(content_type, '|', byte_size, '|', etag, '|', created_at) FROM blobs WHERE [key] = 'over'";
        await this.Provider.Blobs!.PutAsync("over", new MemoryStream(new byte[] { 1 }), "text/plain");
        var before = ((string)(await database.ScalarAsync(Row))!).Split('|');

        var etag = await this.Provider.Blobs.PutAsync("over", new MemoryStream(new byte[] { 1, 2, 3 }));

        ((string)(await database.ScalarAsync(Row))!).Split('|').Should().Equal(string.Empty, "3", etag, before[3]);
    }

    /// <summary>
    /// The contract replaces version 1 by version 1. Here the latest version has another number each time, which a read that looks for the
    /// latest first and then for its value can miss where reading isn't a snapshot.
    /// </summary>
    [Fact]
    public async Task Who_reads_while_several_versions_are_replaced_never_misses_the_variable()
    {
        var scope = VariableScope.ForWorkflow(Guid.NewGuid());
        var variables = this.Provider.Variables;
        var names = Enumerable.Range(0, 30).Select(i => $"v{i}").ToArray();
        await variables.SetVariablesAsync(scope, names.ToDictionary(n => n, _ => (object?)0));
        var writing = true;
        var missing = new System.Collections.Concurrent.ConcurrentBag<string>();
        var reads = 0;

        var readers = Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            while (Volatile.Read(ref writing))
            {
                Interlocked.Increment(ref reads);
                if (i % 2 == 0)
                {
                    var all = await variables.GetAllVariablesAsync(scope);
                    names.Where(n => !all.ContainsKey(n)).ToList().ForEach(n => missing.Add($"{n} in all"));
                }
                else if (await variables.GetVariableAsync(scope, names[i]) is null)
                {
                    missing.Add($"{names[i]} by name");
                }
            }
        })).ToArray();
        await Task.WhenAll(names.Chunk(5).Select(some => Task.Run(async () =>
        {
            for (var round = 0; round < 20; round++)
            {
                foreach (var name in some)
                {
                    await variables.SetVariableAsync(scope, name, round);
                    await variables.SetVariableAsync(scope, name, round);
                    await variables.ReplaceVariableAsync(scope, name, round);
                }
            }
        })));
        Volatile.Write(ref writing, false);
        await Task.WhenAll(readers);

        missing.Should().BeEmpty("there were {0} reads", reads);
    }

    /// <summary>The right rows could also be found by reading all variables of all workflows, which gets slower with each of them.</summary>
    [Fact]
    public async Task Variables_of_a_scope_are_looked_up_by_the_scope()
    {
        for (var i = 0; i < 20; i++)
        {
            await this.Provider.Variables.SetVariableAsync(VariableScope.ForWorkflow(Guid.NewGuid()), "v", i);
        }

        await this.Provider.Variables.GetAllVariablesAsync(VariableScope.ForWorkflow(Guid.NewGuid()));

        var plans = (string)(await database.ScalarAsync("""
            SELECT STRING_AGG(CAST(p.query_plan AS NVARCHAR(MAX)), ' ') FROM sys.dm_exec_query_stats s
            CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) t CROSS APPLY sys.dm_exec_text_query_plan(s.plan_handle, 0, -1) p
            WHERE t.dbid IS NULL AND t.text LIKE '%MAX(%version%variables%OPENJSON%LEFT JOIN%' AND t.text NOT LIKE '%dm_exec%' AND p.dbid = DB_ID()
            """))!;
        var lookups = System.Text.RegularExpressions.Regex.Matches(plans, "<SeekKeys>.*?</SeekKeys>").Select(m => m.Value).Where(k => k.Contains("scope_kind")).ToList();
        lookups.Should().NotBeEmpty().And.OnlyContain(k => k.Contains("scope_id"));
    }

    [Fact]
    public async Task Numbers_and_texts_come_back_exactly_as_they_were()
    {
        var values = new Dictionary<string, object?>
        {
            ["tiny"] = 1.5e-12, ["huge"] = 1.7e300, ["sum"] = 0.1 + 0.2, ["nul"] = "x\0y", ["emoji"] = "🌸", ["long"] = new string('ä', 10_000),
        };
        var json = JsonSerializer.Serialize(values);
        var run = await this.RunAsync();
        var at = new DateTimeOffset(2026, 12, 27, 1, 2, 3, TimeSpan.Zero).AddTicks(1234567);
        const string error = "\"quoted\" \\ \0 \u0001 🌸 <&'>\r\n";

        // Many at once, so that most of them are saved together: that is another way to the database.
        await Task.WhenAll(Enumerable.Range(0, 300).Select(i => this.Provider.ExecutionHistory.RecordNodeExecutionAsync(
            new NodeExecutionRecord(run, $"n{i}", NodeExecutionState.Completed, at, at, Inputs: values, Outputs: values, Error: error))));
        await this.Provider.ExecutionHistory.EndExecutionAsync(run, ExecutionState.Completed, DateTimeOffset.UtcNow, outputs: values);
        var node = new NodeDefinition("n1", "builtin.passthrough", "N1", new LanguageExt.HashMap<string, JsonElement>().Add("limit", JsonSerializer.SerializeToElement(1.5e-12)));
        var workflow = await this.Provider.Workflows.CreateAsync(Workflow(Arr.create(node)));

        JsonSerializer.Serialize((await this.Provider.ExecutionHistory.GetExecutionAsync(run))!.Outputs).Should().Be(json);
        var records = await this.Provider.ExecutionHistory.GetNodeExecutionsAsync(run);
        records.Should().HaveCount(300).And.OnlyContain(r => r.StartedAt == at && r.Error == error);
        records.Select(r => JsonSerializer.Serialize(r.Inputs)).Should().OnlyContain(v => v == json);
        records.Select(r => JsonSerializer.Serialize(r.Outputs)).Should().OnlyContain(v => v == json);
        JsonSerializer.Serialize((await this.Provider.Workflows.GetByIdAsync(workflow))!.Nodes[0]).Should().Be(JsonSerializer.Serialize(node));
    }

    [Fact]
    public async Task More_variables_than_a_statement_has_parameters_can_be_set()
    {
        var scope = VariableScope.ForWorkflow(Guid.NewGuid());
        var values = Enumerable.Range(0, 2500).ToDictionary(i => $"v{i}", i => (object?)i);

        await this.Provider.Variables.SetVariablesAsync(scope, values);
        await this.Provider.Variables.SetVariablesAsync(scope, values);

        (await this.Provider.Variables.GetAllVariablesAsync(scope)).Should().HaveCount(2500);
        (await this.Provider.Variables.GetVariableAsync(scope, "v2499"))!.Version.Should().Be(2);
    }

    [Fact]
    public async Task A_call_that_was_chosen_to_end_a_deadlock_is_run_again()
    {
        await database.ExecuteAsync("CREATE TABLE dead (id INT PRIMARY KEY, n INT NOT NULL); INSERT dead VALUES (1, 0), (2, 0);");
        var factory = new WorkflowDataConnectionFactory(database.ConnectionString);
        using var bothHaveOne = new Barrier(2);
        var calls = 0;
        async Task<bool> AddAsync(int first, int second)
        {
            var again = false;
            return await factory.RunAsync(
                async db =>
                {
                    Interlocked.Increment(ref calls);
                    await using var tx = await db.BeginTransactionAsync();
                    await db.ExecuteAsync($"UPDATE dead SET n = n + 1 WHERE id = {first}");
                    if (!again)
                    {
                        again = true;
                        bothHaveOne.SignalAndWait(TimeSpan.FromSeconds(20)).Should().BeTrue();
                    }

                    await db.ExecuteAsync($"UPDATE dead SET n = n + 1 WHERE id = {second}");
                    await tx.CommitAsync();
                    return true;
                },
                CancellationToken.None);
        }

        await Task.WhenAll(Task.Run(() => AddAsync(1, 2)), Task.Run(() => AddAsync(2, 1)));

        calls.Should().Be(3, "one of the two was undone");
        (await database.ScalarAsync("SELECT STRING_AGG(n, ',') FROM dead")).Should().Be("2,2");
    }

    [Fact]
    public async Task Purging_while_runs_begin_and_end_blocks_nobody_for_good()
    {
        for (var round = 0; round < 4; round++)
        {
            var workflow = await this.Provider.Workflows.CreateAsync(Workflow(Arr<NodeDefinition>.Empty));
            var runs = new List<Guid>();
            for (var i = 0; i < 20; i++)
            {
                runs.Add(await this.RunAsync(workflow));
            }

            var history = this.Provider.ExecutionHistory;
            var work = runs.Select(run => Task.Run(async () =>
            {
                await history.RecordNodeExecutionAsync(new NodeExecutionRecord(run, "n", NodeExecutionState.Completed, DateTimeOffset.UtcNow));
                await history.EndExecutionAsync(run, ExecutionState.Completed, DateTimeOffset.UtcNow);
                await history.GetExecutionsForWorkflowAsync(workflow, ExecutionFilter.None, Pagination.Default);
            })).ToList();
            work.Add(Task.Run(() => this.Provider.Workflows.PurgeAsync(workflow, null)));

            await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(60));

            foreach (var run in runs)
            {
                (await history.GetExecutionAsync(run)).Should().BeNull();
            }
        }
    }

    private static WorkflowDefinition Workflow(Arr<NodeDefinition> nodes) => new(
        Guid.Empty, "specific", null, new Version(1, 0), nodes, Arr<ConnectionDefinition>.Empty, HashMap<string, VariableDefinition>.Empty);

    private Task<Guid> RunAsync(Guid? workflow = null) => this.Provider.ExecutionHistory.CreateExecutionAsync(
        new ExecutionRecord(Guid.NewGuid(), workflow ?? Guid.NewGuid(), ExecutionState.Running, DateTimeOffset.UtcNow));
}

[Trait("Category", "Integration")]
public sealed class SqlServerTextSpecificTests(SqlServerWithText database) : SqlServerSpecificTests<SqlServerWithText>(database)
{
    protected override bool HasJsonType => false;
}

[Trait("Category", "Integration")]
public sealed class SqlServerJsonSpecificTests(SqlServerWithJson database) : SqlServerSpecificTests<SqlServerWithJson>(database)
{
    protected override bool HasJsonType => true;
}
