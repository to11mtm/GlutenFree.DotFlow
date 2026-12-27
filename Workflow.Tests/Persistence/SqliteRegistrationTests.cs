// <copyright file="SqliteRegistrationTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using FluentMigrator.Runner;
using LanguageExt.UnsafeValueAccess;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Core.Models;
using Workflow.Modules.Database.Abstractions;
using Workflow.Modules.Database.Connections;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Sqlite;
using Workflow.Persistence.Sqlite.Migrations;
using Xunit;

/// <summary>
/// Webhook registrations and named database connections in SQLite: ids ignore case, and writes at the same
/// time don't fail. On a file database, so concurrent connections behave like production.
/// </summary>
public sealed class SqliteRegistrationTests : IAsyncLifetime
{
    private const int Rounds = 5;

    private readonly string path = Path.Combine(Path.GetTempPath(), $"registrations-{Guid.NewGuid():N}.db");
    private SqlitePersistenceProvider? provider;

    private IWebhookRegistrationRepository Webhooks => this.provider!.Webhooks!;

    private IDbConnectionRegistry Connections => this.provider!.CreateDbConnectionRegistry(new NoOpConnectionStringProtector());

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
    public async Task Webhook_ids_ignore_case()
    {
        var original = WebhookRegistration.Create("Ab", Guid.NewGuid());
        (await this.Webhooks.RegisterAsync(original)).Success.Should().BeTrue();

        (await this.Webhooks.GetAsync("AB")).Should().Be(original);
        (await this.Webhooks.RegisterAsync(original with { WebhookId = "aB" })).ErrorCode.Should().Be("CONFLICT");

        var changed = original with { WebhookId = "AB", Enabled = false };
        (await this.Webhooks.UpdateAsync(changed)).Success.Should().BeTrue();
        (await this.Webhooks.ListAsync()).Should().Equal([changed], "an update stores the new casing, as in Postgres");

        (await this.Webhooks.DeleteAsync("ab")).Should().BeTrue();
        (await this.Webhooks.ListAsync()).Should().BeEmpty();
        (await this.Webhooks.UpdateAsync(changed)).ErrorCode.Should().Be("NOT_FOUND");
    }

    [Fact]
    public async Task Connection_ids_ignore_case()
    {
        await this.Connections.UpsertAsync(new DbConnectionDescriptor("Ab", "postgres", "Host=a", "A"));
        (await this.Connections.GetAsync("AB")).IsSome.Should().BeTrue();

        var changed = new DbConnectionDescriptor("aB", "sqlite", "Data Source=b", null, Enabled: false);
        await this.Connections.UpsertAsync(changed);
        (await this.Connections.ListAsync()).Should().Equal([changed], "another casing is the same connection");
        (await this.Connections.GetAsync("ab")).ValueUnsafe().Should().Be(changed);

        (await this.Connections.DeleteAsync("AB")).Should().BeTrue();
        (await this.Connections.ListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Webhooks_that_differed_only_in_case_before_the_upgrade_stay_apart_and_an_exact_id_wins()
    {
        await using var old = await OldDatabase.CreateAsync("""
            INSERT INTO webhook_registrations (webhook_id, workflow_def_id, allowed_methods, secret_key, signature_scheme, created_at, enabled) VALUES
                ('Ab', '11111111-1111-1111-1111-111111111111', '["POST"]', 'key-1', 'github', '2026-01-01T00:00:00.0000000+00:00', 1),
                ('ab', '22222222-2222-2222-2222-222222222222', '["GET"]', NULL, NULL, '2026-01-02T00:00:00.0000000+00:00', 0),
                ('Solo', '33333333-3333-3333-3333-333333333333', '["PUT"]', NULL, NULL, '2026-01-03T00:00:00.0000000+00:00', 1);
            """);
        var before = await old.RowsAsync("webhook_registrations", "webhook_id");
        await old.UpgradeAsync();
        (await old.RowsAsync("webhook_registrations", "webhook_id")).Should().Equal(before, "every row is kept as it was");
        var webhooks = old.Provider.Webhooks!;

        var (first, second) = ((await webhooks.GetAsync("Ab"))!, (await webhooks.GetAsync("ab"))!);
        (first.WorkflowDefinitionId.ToString()[0], first.SecretKey.ValueUnsafe(), first.Enabled).Should().Be(('1', "key-1", true));
        (second.WorkflowDefinitionId.ToString()[0], second.SecretKey.IsNone, second.Enabled).Should().Be(('2', true, false));
        (await webhooks.GetAsync("SOLO"))!.WebhookId.Should().Be("Solo");

        // Which one "AB" means isn't clear, so it is neither.
        var unclear = first with { WebhookId = "AB" };
        (await webhooks.GetAsync("AB")).Should().BeNull();
        (await webhooks.UpdateAsync(unclear)).ErrorCode.Should().Be("NOT_FOUND");
        (await webhooks.DeleteAsync("AB")).Should().BeFalse();
        (await webhooks.RegisterAsync(unclear)).ErrorCode.Should().Be("CONFLICT");

        (await webhooks.UpdateAsync(second with { Enabled = true })).Success.Should().BeTrue();
        (await webhooks.GetAsync("ab")).Should().Be(second with { Enabled = true });
        (await webhooks.GetAsync("Ab")).Should().Be(first);

        // The one that is left is an ordinary webhook, and gets no twin again.
        (await webhooks.DeleteAsync("Ab")).Should().BeTrue();
        (await webhooks.GetAsync("AB"))!.WebhookId.Should().Be("ab");
        (await webhooks.RegisterAsync(first)).ErrorCode.Should().Be("CONFLICT");
        (await webhooks.DeleteAsync("AB")).Should().BeTrue();
        (await webhooks.RegisterAsync(first)).Success.Should().BeTrue();
    }

    [Fact]
    public async Task Connections_that_differed_only_in_case_before_the_upgrade_stay_apart_and_an_exact_id_wins()
    {
        await using var old = await OldDatabase.CreateAsync("""
            INSERT INTO db_connections (connection_id, provider_key, connection_string_encrypted, display_name, enabled) VALUES
                ('Ab', 'postgres', 'Host=1', 'One', 1), ('ab', 'sqlite', 'Data Source=2', NULL, 0), ('Solo', 'sqlite', 'Data Source=3', NULL, 1);
            """);
        var before = await old.RowsAsync("db_connections", "connection_id");
        await old.UpgradeAsync();
        (await old.RowsAsync("db_connections", "connection_id")).Should().Equal(before, "every row is kept as it was");
        var connections = old.Provider.CreateDbConnectionRegistry(new NoOpConnectionStringProtector());

        var first = new DbConnectionDescriptor("Ab", "postgres", "Host=1", "One");
        var second = new DbConnectionDescriptor("ab", "sqlite", "Data Source=2", null, Enabled: false);
        (await connections.GetAsync("Ab")).ValueUnsafe().Should().Be(first);
        (await connections.GetAsync("ab")).ValueUnsafe().Should().Be(second);
        (await connections.GetAsync("AB")).IsNone.Should().BeTrue("it isn't clear which one is meant");
        (await connections.DeleteAsync("AB")).Should().BeFalse();
        (await connections.GetAsync("SOLO")).IsSome.Should().BeTrue();

        second = second with { ConnectionString = "Data Source=new" };
        await connections.UpsertAsync(second);
        var third = first with { Id = "AB", ConnectionString = "Host=3" };
        await connections.UpsertAsync(third);
        (await connections.ListAsync()).Where(c => c.Id != "Solo").Should().BeEquivalentTo([first, second, third], "none overwrites another");

        // The one that is left is an ordinary connection, and gets no twin again.
        (await connections.DeleteAsync("Ab")).Should().BeTrue();
        (await connections.DeleteAsync("ab")).Should().BeTrue();
        await connections.UpsertAsync(second);
        (await connections.ListAsync()).Where(c => c.Id != "Solo").Should().Equal(second);
    }

    [Fact]
    public async Task Undoing_the_migration_keeps_every_row()
    {
        await using var old = await OldDatabase.CreateAsync("""
            INSERT INTO webhook_registrations (webhook_id, workflow_def_id, allowed_methods, created_at) VALUES ('Ab', '1', '[]', 'x'), ('ab', '2', '[]', 'y');
            INSERT INTO db_connections (connection_id, provider_key, connection_string_encrypted) VALUES ('Ab', 'a', '1'), ('ab', 'b', '2');
            """);
        var webhooks = await old.RowsAsync("webhook_registrations", "webhook_id");
        var connections = await old.RowsAsync("db_connections", "connection_id");

        await old.UpgradeAsync();
        old.Migrate(runner => runner.MigrateDown(15));

        (await old.RowsAsync("webhook_registrations", "webhook_id")).Should().Equal(webhooks);
        (await old.RowsAsync("db_connections", "connection_id")).Should().Equal(connections);
        await old.UpgradeAsync();
    }

    [Fact]
    public async Task Webhooks_registered_at_the_same_time_give_one_success_and_conflicts()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var id = $"race-{round}";
            var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
                this.Webhooks.RegisterAsync(WebhookRegistration.Create(id, Guid.NewGuid())))));

            results.Count(r => r.Success).Should().Be(1);
            results.Where(r => !r.Success).Should().OnlyContain(r => r.ErrorCode == "CONFLICT");
        }
    }

    [Fact]
    public async Task Connections_saved_at_the_same_time_leave_one_row_and_no_error()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var id = $"race-{round}";
            await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() =>
                this.Connections.UpsertAsync(new DbConnectionDescriptor(id, "sqlite", $"Data Source={i}")))));

            (await this.Connections.ListAsync()).Should().ContainSingle(c => c.Id == id);
        }
    }

    /// <summary>A database file from before ids ignored case.</summary>
    private sealed class OldDatabase : IAsyncDisposable
    {
        private readonly string path = Path.Combine(Path.GetTempPath(), $"registrations-old-{Guid.NewGuid():N}.db");

        private OldDatabase() => this.Provider = new SqlitePersistenceProvider(this.ConnectionString);

        public SqlitePersistenceProvider Provider { get; }

        private string ConnectionString => $"Data Source={this.path}";

        public static async Task<OldDatabase> CreateAsync(string sql)
        {
            var old = new OldDatabase();
            old.Migrate(runner => runner.MigrateUp(15));
            await using var conn = new SqliteConnection(old.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = new SqliteCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
            return old;
        }

        public void Migrate(Action<IMigrationRunner> migrate)
        {
            using var services = new ServiceCollection()
                .AddFluentMigratorCore()
                .ConfigureRunner(rb => rb.AddSQLite().WithGlobalConnectionString(this.ConnectionString)
                    .ScanIn(typeof(Migration_001_InitialSchema).Assembly).For.Migrations())
                .BuildServiceProvider();
            migrate(services.GetRequiredService<IMigrationRunner>());
        }

        public Task UpgradeAsync() => this.Provider.InitializeAsync();

        /// <summary>Every row as text, in the order it was added, without the column that the migration adds.</summary>
        public async Task<List<string>> RowsAsync(string table, string id)
        {
            await using var conn = new SqliteConnection(this.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = new SqliteCommand($"SELECT * FROM {table} ORDER BY rowid", conn);
            await using var reader = await cmd.ExecuteReaderAsync();
            var rows = new List<string>();
            while (await reader.ReadAsync())
            {
                reader.GetName(0).Should().Be(id);
                rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount)
                    .Where(i => reader.GetName(i) != "case_twin")
                    .Select(i => $"{reader.GetName(i)}={reader.GetValue(i)}")));
            }

            return rows;
        }

        public async ValueTask DisposeAsync()
        {
            await this.Provider.DisposeAsync();
            SqliteConnection.ClearAllPools();
            File.Delete(this.path);
        }
    }
}
