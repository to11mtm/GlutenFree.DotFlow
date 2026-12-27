// <copyright file="PostgresWorkflowRevisionTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using System;
using System.Threading.Tasks;
using FluentAssertions;
using FluentMigrator.Runner;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Postgres;
using Workflow.Persistence.Postgres.Migrations;
using Workflow.Tests.Persistence;
using Xunit;

/// <summary>The contract against Postgres.</summary>
[Trait("Category", "Integration")]
public sealed class PostgresWorkflowRevisionTests : WorkflowRevisionContract, IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder()
        .WithImage("postgres:15-alpine")
        .WithDatabase("revision_test")
        .WithUsername("test")
        .WithPassword("test")
        .Build();

    private PostgresPersistenceProvider? provider;

    protected override IPersistenceProvider Provider => this.provider!;

    public async Task InitializeAsync()
    {
        await this.container.StartAsync();
        this.provider = new PostgresPersistenceProvider(this.container.GetConnectionString());
        await this.provider.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await this.provider!.DisposeAsync();
        await this.container.DisposeAsync();
    }

    protected override Task ExecuteSqlAsync(string sql) => ExecuteAsync(this.container.GetConnectionString(), sql);

    [Fact]
    public async Task Migration_makes_existing_workflows_revision_1()
    {
        await this.ExecuteSqlAsync("CREATE DATABASE upgrade_test");
        var cs = new NpgsqlConnectionStringBuilder(this.container.GetConnectionString()) { Database = "upgrade_test" }.ConnectionString;
        using (var sp = new ServiceCollection()
            .AddFluentMigratorCore()
            .ConfigureRunner(rb => rb.AddPostgres().WithGlobalConnectionString(cs)
                .ScanIn(typeof(Migration_001_InitialSchema).Assembly).For.Migrations())
            .BuildServiceProvider())
        {
            sp.GetRequiredService<IMigrationRunner>().MigrateUp(8);
        }

        var id = Guid.NewGuid();
        var json = $$"""{"id":"{{id}}","name":"old","version":"2.1","nodes":[],"connections":[],"variables":{} }""";
        await ExecuteAsync(cs, $"""
            INSERT INTO workflows (id, name, definition, version, is_active, created_at, updated_at)
            VALUES ('{id}', 'old', '{json}', '2.1', true, '2026-01-01T00:00:00Z', '2026-02-01T00:00:00Z');
            """);

        await PostgresMigrationRunner.RunMigrationsAsync(cs);

        await using var upgraded = new PostgresPersistenceProvider(cs);
        await upgraded.InitializeAsync();
        IWorkflowRepository workflows = upgraded.Workflows;
        var current = await workflows.GetByIdAsync(id);
        current!.Revision.Should().Be(1);
        (await workflows.UpdateAsync(id, current with { Name = "new" }, new ChangeContext("ann", true))).Revision.Should().Be(2);
        (await workflows.GetRevisionAsync(id, 1))!.Name.Should().Be("old");
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }
}
