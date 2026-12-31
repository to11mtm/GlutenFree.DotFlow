// <copyright file="SqliteRunWaitStoreTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using System;
using System.IO;
using System.Threading.Tasks;
using FluentAssertions;
using FluentMigrator.Runner;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Sqlite;
using Workflow.Persistence.Sqlite.Migrations;
using Xunit;

/// <summary>The contract against SQLite.</summary>
public sealed class SqliteRunWaitStoreTests : RunWaitStoreContract, IAsyncLifetime
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"waits-{Guid.NewGuid():N}.db");
    private SqlitePersistenceProvider? provider;

    protected override IPersistenceProvider Provider => this.provider!;

    public async Task InitializeAsync()
    {
        this.provider = new SqlitePersistenceProvider($"Data Source={this.path}");
        await this.provider.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await this.provider!.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(this.path);
    }

    [Fact]
    public async Task TimesAreStoredAsUtcText_WhichIsComparedAsText()
    {
        var run = await this.RunAsync();

        await this.Provider.RunWaits!.SignalAsync(run, "approval", new byte[] { 1 }, Answerer.ByAddress, new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.FromHours(2)));

        (await this.CountAsync($"SELECT COUNT(*) FROM run_waits WHERE execution_id = '{run}' AND answered_at = '2026-12-26T10:00:00.0000000+00:00'"))
            .Should().Be(1);
    }

    [Fact]
    public async Task ARunThatWaitedBeforeTheUpgrade_CanBeListedAndAnsweredAsBefore()
    {
        using var file = new TestDatabaseFile("old");
        var run = Guid.NewGuid();
        using (var services = new ServiceCollection()
            .AddFluentMigratorCore()
            .ConfigureRunner(rb => rb.AddSQLite().WithGlobalConnectionString(file.ConnectionString)
                .ScanIn(typeof(Migration_001_InitialSchema).Assembly).For.Migrations())
            .BuildServiceProvider())
        {
            services.GetRequiredService<IMigrationRunner>().MigrateUp(17);
        }

        await using (var conn = new SqliteConnection(file.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                INSERT INTO executions (id, workflow_id, state, started_at) VALUES ('{run}', '{Guid.NewGuid()}', 'Waiting', '2026-12-26T10:00:00.0000000+00:00');
                INSERT INTO execution_ownership (execution_id, workflow_id, owner, resumable, sequence, checkpoint) VALUES ('{run}', '{Guid.NewGuid()}', 'waiting', 0, 1, x'09');
                INSERT INTO run_waits (execution_id, node_id, open, since) VALUES ('{run}', 'approval', 1, '2026-12-26T10:00:00.0000000+00:00');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        await using var upgraded = new SqlitePersistenceProvider(file.ConnectionString);
        await upgraded.InitializeAsync();
        await AnOldWaitStillWorksAsync(upgraded, run);
    }

    protected override async Task<long> CountAsync(string sql)
    {
        await using var conn = new SqliteConnection(this.provider!.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
}
