// <copyright file="PostgresRunWaitStoreTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using System;
using System.Threading.Tasks;
using FluentMigrator.Runner;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Postgres;
using Workflow.Persistence.Postgres.Migrations;
using Workflow.Tests.Persistence;
using Xunit;

/// <summary>The contract against Postgres. One container serves all its tests.</summary>
[Trait("Category", "Integration")]
public sealed class PostgresRunWaitStoreTests : RunWaitStoreContract, IClassFixture<PostgresRunWaitStoreTests.Database>
{
    private readonly Database database;

    public PostgresRunWaitStoreTests(Database database) => this.database = database;

    protected override IPersistenceProvider Provider => this.database.Provider;

    [Fact]
    public async Task ARunThatWaitedBeforeTheUpgrade_CanBeListedAndAnsweredAsBefore()
    {
        await ExecuteAsync(this.database.Provider.ConnectionString, "CREATE DATABASE waits_upgrade");
        var old = new NpgsqlConnectionStringBuilder(this.database.Provider.ConnectionString) { Database = "waits_upgrade" }.ConnectionString;
        using (var services = new ServiceCollection()
            .AddFluentMigratorCore()
            .ConfigureRunner(rb => rb.AddPostgres().WithGlobalConnectionString(old).ScanIn(typeof(Migration_001_InitialSchema).Assembly).For.Migrations())
            .BuildServiceProvider())
        {
            services.GetRequiredService<IMigrationRunner>().MigrateUp(16);
        }

        var run = Guid.NewGuid();
        await ExecuteAsync(old, $"""
            INSERT INTO executions (id, workflow_id, state, started_at) VALUES ('{run}', '{Guid.NewGuid()}', 'Waiting', '2026-12-26T10:00:00Z');
            INSERT INTO execution_ownership (execution_id, workflow_id, owner, resumable, sequence, checkpoint) VALUES ('{run}', '{Guid.NewGuid()}', 'waiting', false, 1, '\x09');
            INSERT INTO run_waits (execution_id, node_id, open, since) VALUES ('{run}', 'approval', true, '2026-12-26T10:00:00Z');
            """);

        await using var upgraded = new PostgresPersistenceProvider(old);
        await upgraded.InitializeAsync();
        await AnOldWaitStillWorksAsync(upgraded, run);
    }

    [Fact]
    public Task ATypeCannotChange_UntilTheAnswerThatWasCheckedAgainstIt_IsStored() => this.ATypeCannotChangeUntilTheAnswerIsStoredAsync(
        async () =>
        {
            var connection = new NpgsqlConnection(this.database.Provider.ConnectionString);
            await connection.OpenAsync();
            return connection;
        },
        "SELECT pg_backend_pid()",
        "SELECT node_id FROM run_waits WHERE execution_id = @run FOR SHARE",
        "SELECT pid FROM pg_stat_activity WHERE datname = current_database() AND @blocker = ANY (pg_blocking_pids(pid))");

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    protected override async Task<long> CountAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(this.database.Provider.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    public sealed class Database : IAsyncLifetime
    {
        private readonly PostgreSqlContainer container = new PostgreSqlBuilder()
            .WithImage("postgres:15-alpine")
            .WithDatabase("waits_test")
            .WithUsername("test")
            .WithPassword("test")
            .Build();

        public PostgresPersistenceProvider Provider { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            await this.container.StartAsync();
            this.Provider = new PostgresPersistenceProvider(this.container.GetConnectionString());
            await this.Provider.InitializeAsync();
        }

        public async Task DisposeAsync()
        {
            await this.Provider.DisposeAsync();
            await this.container.DisposeAsync();
        }
    }
}
