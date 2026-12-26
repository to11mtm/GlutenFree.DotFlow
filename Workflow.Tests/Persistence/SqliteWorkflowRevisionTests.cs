// <copyright file="SqliteWorkflowRevisionTests.cs" company="GlutenFree">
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
using Workflow.Persistence.Models;
using Workflow.Persistence.Sqlite;
using Workflow.Persistence.Sqlite.Migrations;
using Xunit;

/// <summary>The contract against SQLite, on a file database so concurrent connections behave like production.</summary>
public sealed class SqliteWorkflowRevisionTests : WorkflowRevisionContract, IAsyncLifetime
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"revisions-{Guid.NewGuid():N}.db");
    private SqlitePersistenceProvider? provider;

    protected override IPersistenceProvider Provider => this.provider!;

    private string ConnectionString => $"Data Source={this.path}";

    public async Task InitializeAsync()
    {
        this.provider = new SqlitePersistenceProvider(this.ConnectionString);
        await this.provider.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await this.provider!.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(this.path);
    }

    protected override Task ExecuteSqlAsync(string sql) => ExecuteAsync(this.ConnectionString, sql);

    [Fact]
    public async Task Migration_makes_existing_workflows_revision_1()
    {
        var file = Path.Combine(Path.GetTempPath(), $"revisions-upgrade-{Guid.NewGuid():N}.db");
        var cs = $"Data Source={file}";
        var id = Guid.NewGuid();
        try
        {
            using (var sp = new ServiceCollection()
                .AddFluentMigratorCore()
                .ConfigureRunner(rb => rb.AddSQLite().WithGlobalConnectionString(cs)
                    .ScanIn(typeof(Migration_001_InitialSchema).Assembly).For.Migrations())
                .BuildServiceProvider())
            {
                sp.GetRequiredService<IMigrationRunner>().MigrateUp(9);
            }

            var json = $$"""{"id":"{{id}}","name":"old","version":"2.1","nodes":[],"connections":[],"variables":{} }""";
            await ExecuteAsync(cs, $"""
                INSERT INTO workflows (id, name, definition, version, is_active, created_at, updated_at)
                VALUES ('{id}', 'old', '{json}', '2.1', 1, '2026-01-01T00:00:00.0000000+00:00', '2026-02-01T00:00:00.0000000+00:00');
                INSERT INTO executions (id, workflow_id, state, started_at)
                VALUES ('{id}', '{id}', 'Completed', '2026-02-02T00:00:00.0000000+00:00');
                """);

            await SqliteMigrationRunner.RunMigrationsAsync(cs);

            var upgraded = new SqlitePersistenceProvider(cs);
            IWorkflowRepository workflows = upgraded.Workflows;
            var current = await workflows.GetByIdAsync(id);
            current!.Revision.Should().Be(1);
            (await upgraded.ExecutionHistory.GetExecutionAsync(id))!.WorkflowRevision.Should().BeNull();
            (await workflows.UpdateAsync(id, current with { Name = "new" }, new ChangeContext("ann", true))).Revision.Should().Be(2);
            (await workflows.GetRevisionAsync(id, 1))!.Name.Should().Be("old");
            var first = (await workflows.ListRevisionsAsync(id, new Pagination(1, 20))).Items[^1];
            (first.VersionLabel, first.SavedBy, first.SavedAt.Month).Should().Be(("2.1", null, 2));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }
}
