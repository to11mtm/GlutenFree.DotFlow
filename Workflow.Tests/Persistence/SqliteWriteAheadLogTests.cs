// <copyright file="SqliteWriteAheadLogTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LinqToDB;
using LinqToDB.Async;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Workflow.Core.Models;
using Workflow.Persistence.Models;
using Workflow.Persistence.Sqlite;
using Workflow.Persistence.Sqlite.Data;
using Workflow.Persistence.Sqlite.Data.Entities;
using Xunit;

/// <summary>
/// Runs alone: other tests that delete a database in a file close all pooled connections of the process, and SQLite removes the log when the last
/// connection is closed.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WriteAheadLogCollection
{
    /// <summary>The name.</summary>
    public const string Name = "write-ahead log";
}

/// <summary>SQLite on a file: the write-ahead log, and one writer at a time.</summary>
[Collection(WriteAheadLogCollection.Name)]
public sealed class SqliteWriteAheadLogTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    private static readonly VariableScope Scope = VariableScope.Global;

    private readonly string folder = Directory.CreateTempSubdirectory("dotflow-wal-").FullName;

    private string File => Path.Combine(this.folder, "runs.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(this.folder, recursive: true);
    }

    [Fact]
    public async Task A_file_gets_the_log_also_one_from_before_and_loses_it_when_it_is_switched_off()
    {
        // In this order: from before, new version, switched off, on again.
        foreach (var (use, mode) in new[] { (false, "delete"), (true, "wal"), (false, "delete"), (true, "wal") })
        {
            await using var provider = await this.StartAsync(use);

            this.Mode().Should().Be(mode);
            provider.WriteAheadLogProblem.Should().BeNull();
            await provider.Variables.SetVariableAsync(Scope, "count", 1);
        }

        await using var last = await this.StartAsync();
        (await last.Variables.GetVariableHistoryAsync(Scope, "count")).Should().HaveCount(4, "nothing is lost on the way");
    }

    [Fact]
    public async Task After_a_stop_everything_is_in_the_one_file()
    {
        var provider = await this.StartAsync();
        await provider.Variables.SetVariableAsync(Scope, "x", "saved last");
        System.IO.File.Exists(this.File + "-wal").Should().BeTrue("the log is in use");

        await provider.DisposeAsync();

        Directory.GetFiles(this.folder).Select(Path.GetFileName).Should().Equal("runs.db");
        var copy = Path.Combine(this.folder, "copy.db");
        System.IO.File.Copy(this.File, copy);
        await using var restored = new SqlitePersistenceProvider($"Data Source={copy}");
        await restored.InitializeAsync();
        (await restored.Variables.GetVariableAsync(Scope, "x"))!.Value!.ToString().Should().Be("saved last");
    }

    [Fact]
    public async Task After_many_calls_at_once_no_connection_is_left_open()
    {
        var provider = await this.StartAsync();
        var run = await provider.ExecutionHistory.CreateExecutionAsync(new ExecutionRecord(Guid.NewGuid(), Guid.NewGuid(), ExecutionState.Running, DateTimeOffset.UtcNow));

        // Good ones, some that the database refuses, and some that are cancelled on the way.
        await Task.WhenAll(Enumerable.Range(0, 400).Select(i => Task.Run(async () =>
        {
            using var cancel = new CancellationTokenSource(i % 5 == 0 ? i % 40 : Timeout.Infinite);
            try
            {
                Task call = (i % 4) switch
                {
                    0 => provider.Variables.SetVariableAsync(Scope, $"v{i % 7}", i, cancel.Token),
                    1 => provider.Variables.GetAllVariablesAsync(Scope, cancel.Token),
                    2 => provider.ExecutionHistory.RecordNodeExecutionAsync(new NodeExecutionRecord(run, i % 3 == 0 ? null! : "n", NodeExecutionState.Completed, DateTimeOffset.UtcNow), cancel.Token),
                    _ => provider.CompletionNotices!.TakeDueAsync("e", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1), 5, cancel.Token),
                };
                await call;
            }
            catch (Exception ex) when (ex is OperationCanceledException or SqliteException)
            {
                // As planned.
            }
        }))).WaitAsync(Patience);

        // Waits for its turn, so for node records whose callers have given up too.
        await provider.ExecutionHistory.RecordNodeExecutionAsync(new NodeExecutionRecord(run, "last", NodeExecutionState.Completed, DateTimeOffset.UtcNow)).WaitAsync(Patience);
        await provider.DisposeAsync();

        Directory.GetFiles(this.folder).Select(Path.GetFileName).Should().Equal("runs.db");
    }

    [Fact]
    public async Task Reading_doesnt_wait_for_a_writer_but_the_next_writer_does()
    {
        await using var provider = await this.StartAsync();
        await provider.Variables.SetVariableAsync(Scope, "x", "old");

        // Another provider with the same file, as in a composite, and with another way to write its name.
        await using var other = new SqlitePersistenceProvider($"Data Source={Path.Combine(this.folder, ".", "runs.db")};Default Timeout=1");
        Task write;
        await using (var writer = await new WorkflowDataConnectionFactory($"Data Source={this.File}").CreateForWritingAsync())
        {
            await using var tx = await writer.BeginTransactionAsync();
            await writer.Variables.Where(v => v.Name == "x").Set(v => v.Value, "\"changed\"").UpdateAsync();

            (await provider.Variables.GetVariableAsync(Scope, "x").WaitAsync(Patience))!.Value!.ToString().Should().Be("old");
            write = Task.Run(() => other.Variables.SetVariableAsync(Scope, "x", "new"));

            // Longer than its connection would wait for a lock. It isn't at the database yet.
            await Task.Delay(TimeSpan.FromSeconds(2));
            write.IsCompleted.Should().BeFalse();
            await tx.CommitAsync();
        }

        await write.WaitAsync(Patience);
        (await provider.Variables.GetVariableHistoryAsync(Scope, "x")).Select(v => v.Value!.ToString()).Should().Equal("changed", "new");
    }

    [Fact]
    public async Task A_writer_that_gives_up_or_fails_lets_the_next_one_go_on()
    {
        await using var provider = await this.StartAsync();
        var factory = new WorkflowDataConnectionFactory($"Data Source={this.File}");
        await using (await factory.CreateForWritingAsync())
        {
            using var cancel = new CancellationTokenSource(50);
            var impatient = () => provider.Variables.SetVariableAsync(Scope, "x", 1, cancel.Token);
            await impatient.Should().ThrowAsync<OperationCanceledException>();
        }

        var broken = async () =>
        {
            await using var db = await factory.CreateForWritingAsync();
            await db.InsertAsync(new ExecutionNodeEntity { NodeId = null! });
        };
        await broken.Should().ThrowAsync<SqliteException>();

        // Disposed twice, it must not let two in.
        var twice = await factory.CreateForWritingAsync();
        await twice.DisposeAsync();
        twice.Dispose();
        await using var one = await factory.CreateForWritingAsync().WaitAsync(Patience);
        var second = factory.CreateForWritingAsync();
        await Task.Delay(100);
        second.IsCompleted.Should().BeFalse();
        await one.DisposeAsync();
        await (await second.WaitAsync(Patience)).DisposeAsync();
    }

    [Fact]
    public async Task While_another_process_is_at_the_file_it_stays_as_it_is_and_says_so()
    {
        await (await this.StartAsync(writeAheadLog: false)).DisposeAsync();
        await using var other = new SqliteConnection($"Data Source={this.File};Pooling=False");
        await other.OpenAsync();
        await using var reading = other.BeginTransaction(deferred: true);
        await using (var read = other.CreateCommand())
        {
            read.Transaction = reading;
            read.CommandText = "SELECT COUNT(*) FROM workflows";
            await read.ExecuteScalarAsync();
        }

        var problem = await WriteAheadLog.SetAsync(new WorkflowDataConnectionFactory($"Data Source={this.File}"), wanted: true);

        problem.Should().Contain("locked");
        this.Mode().Should().Be("delete");
    }

    [Fact]
    public async Task A_database_in_memory_has_none_and_no_problem()
    {
        await using var provider = new SqlitePersistenceProvider($"Data Source=wal-{Guid.NewGuid():N};Mode=Memory;Cache=Shared");
        await provider.InitializeAsync();
        await provider.Variables.SetVariableAsync(Scope, "x", 1);

        provider.WriteAheadLogProblem.Should().BeNull();
        (await provider.Variables.GetVariableAsync(Scope, "x")).Should().NotBeNull();
    }

    [Fact]
    public void Drives_of_other_computers_are_told_apart()
    {
        WriteAheadLog.IsOnNetworkDrive(this.File).Should().BeFalse();
        if (OperatingSystem.IsWindows())
        {
            WriteAheadLog.IsOnNetworkDrive(@"\\server\share\runs.db").Should().BeTrue();
            WriteAheadLog.IsOnNetworkDrive(@"\\?\UNC\server\share\runs.db").Should().BeTrue();
            WriteAheadLog.IsOnNetworkDrive(@"\\?\" + this.File).Should().BeFalse();
        }
    }

    [Fact]
    public async Task The_server_follows_its_setting_and_leaves_one_file()
    {
        foreach (var (setting, mode) in new[] { (null, "wal"), ("false", "delete"), ("true", "wal") })
        {
            await using (var server = this.Server(setting))
            {
                using var client = server.CreateClient();
                (await client.GetAsync("/api/v1/health")).IsSuccessStatusCode.Should().BeTrue();
                this.Mode().Should().Be(mode, "the setting is {0}", setting);
            }

            // The program goes on for a moment after the server has stopped.
            var until = DateTime.UtcNow + Patience;
            while (Directory.GetFiles(this.folder).Length > 1 && DateTime.UtcNow < until)
            {
                await Task.Delay(50);
            }

            Directory.GetFiles(this.folder).Select(Path.GetFileName).Should().Equal("runs.db");
        }

        var typo = () => this.Server("off").CreateClient();
        typo.Should().Throw<Exception>().Which.ToString().Should().Contain("Persistence:WriteAheadLog is 'off'");
    }

#if DEBUG
    [Fact]
    public async Task A_connection_for_reading_refuses_to_write_in_a_debug_build()
    {
        await using var provider = await this.StartAsync();
        await using var db = new WorkflowDataConnectionFactory($"Data Source={this.File}").Create();

        var write = () => db.Variables.Where(v => v.Name == "x").DeleteAsync();

        await write.Should().ThrowAsync<InvalidOperationException>().WithMessage("*CreateForWritingAsync*");
    }
#endif

    private WebApplicationFactory<Program> Server(string? setting) => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
    {
        b.UseSetting("Persistence:Provider", "sqlite");
        b.UseSetting("Persistence:ConnectionString", $"Data Source={this.File}");
        b.UseSetting("Persistence:WriteAheadLog", setting);
    });

    private async Task<SqlitePersistenceProvider> StartAsync(bool writeAheadLog = true)
    {
        var provider = new SqlitePersistenceProvider($"Data Source={this.File}", writeAheadLog);
        await provider.InitializeAsync();
        return provider;
    }

    private string Mode()
    {
        using var connection = new SqliteConnection($"Data Source={this.File};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode;";
        return (string)command.ExecuteScalar()!;
    }
}
