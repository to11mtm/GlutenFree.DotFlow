// <copyright file="PostgresSharedRegistrationTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using System.Data.Common;
using FluentAssertions;
using Npgsql;
using Testcontainers.PostgreSql;
using Workflow.Modules.Database.Abstractions;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Postgres;
using Xunit;

/// <summary>The contract against Postgres.</summary>
[Trait("Category", "Integration")]
public sealed class PostgresSharedRegistrationTests : SharedRegistrationContract, IClassFixture<PostgresSharedRegistrationTests.Database>
{
    private readonly Database _database;

    public PostgresSharedRegistrationTests(Database database) => _database = database;

    protected override string ProviderName => "postgres";

    protected override string ConnectionString => _database.ConnectionString;

    protected override IPersistenceProvider NewProvider(string connectionString) => new PostgresPersistenceProvider(connectionString);

    protected override DbConnection Connect(string connectionString) => new NpgsqlConnection(connectionString);

    protected override async Task<string> NewDatabaseAsync()
    {
        var name = $"d{Guid.NewGuid():N}";
        await using var conn = Connect(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"CREATE DATABASE {name}";
        await cmd.ExecuteNonQueryAsync();
        return new NpgsqlConnectionStringBuilder(ConnectionString) { Database = name }.ConnectionString;
    }

    [Fact]
    public async Task A_row_that_an_older_server_adds_at_the_same_time_is_changed_and_not_an_error()
    {
        // During a rolling update both write to the same tables. The older one has added the row but not committed, so the newer one finds none to
        // change, wants to add it, and has to wait for the older one.
        var id = $"Mixed-{Guid.NewGuid():N}";
        await using var older = new NpgsqlConnection(ConnectionString);
        await older.OpenAsync();
        await using var transaction = await older.BeginTransactionAsync();
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO table_catalog (connection_id, table_name) VALUES (@id, 'T')
            ON CONFLICT (lower(connection_id), lower(table_name)) DO UPDATE SET connection_id = excluded.connection_id
            """,
            older))
        {
            insert.Parameters.AddWithValue("id", id.ToUpperInvariant());
            await insert.ExecuteNonQueryAsync();
        }

        var catalog = new PostgresPersistenceProvider(ConnectionString).CreateTableCatalog();
        var newer = catalog.UpsertAsync(new WorkflowTableMetadata(id, "t", Schema: "new"));
        await using (var waiting = new NpgsqlCommand(
            "SELECT count(*) FROM pg_locks WHERE NOT granted AND transactionid = pg_current_xact_id()::xid", older))
        {
            for (var i = 0; i < 200 && (long)(await waiting.ExecuteScalarAsync())! == 0; i++)
            {
                await Task.Delay(25);
            }
        }

        newer.IsCompleted.Should().BeFalse("it waits for the older one");
        await transaction.CommitAsync();
        await newer.WaitAsync(TimeSpan.FromSeconds(30));

        var only = (await catalog.ListAsync(id)).Should().ContainSingle().Subject;
        (only.ConnectionId, only.TableName, only.Schema).Should().Be((id, "t", "new"));
    }

    /// <summary>One Postgres container for the class, migrated.</summary>
    public sealed class Database : IAsyncLifetime
    {
        private readonly PostgreSqlContainer _container = new PostgreSqlBuilder().WithImage("postgres:15-alpine").Build();

        public string ConnectionString => _container.GetConnectionString();

        public async Task InitializeAsync()
        {
            await _container.StartAsync();
            await new PostgresPersistenceProvider(ConnectionString).InitializeAsync();
        }

        public async Task DisposeAsync() => await _container.DisposeAsync();
    }
}
