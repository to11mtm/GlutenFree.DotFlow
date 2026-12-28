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
    public async Task Upserts_beside_those_of_an_older_server_leave_one_row_and_no_error()
    {
        // During a rolling update both write to the same table. This is the statement of the version before linq2db.
        const string Older =
            """
            INSERT INTO table_catalog (connection_id, table_name) VALUES (@connection, @table)
            ON CONFLICT (lower(connection_id), lower(table_name)) DO UPDATE SET connection_id = excluded.connection_id, table_name = excluded.table_name
            """;
        var catalog = new PostgresPersistenceProvider(ConnectionString).CreateTableCatalog();
        for (var round = 0; round < 20; round++)
        {
            var connection = $"Mixed-{Guid.NewGuid():N}";

            await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(async () =>
            {
                if (i % 2 == 0)
                {
                    await catalog.UpsertAsync(new WorkflowTableMetadata(connection, "T", null, null, null, null));
                    return;
                }

                await using var conn = new NpgsqlConnection(ConnectionString);
                await conn.OpenAsync();
                await using var cmd = new NpgsqlCommand(Older, conn);
                cmd.Parameters.AddWithValue("connection", connection.ToUpperInvariant());
                cmd.Parameters.AddWithValue("table", "t");
                await cmd.ExecuteNonQueryAsync();
            })));

            (await catalog.ListAsync(connection)).Should().ContainSingle();
        }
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
