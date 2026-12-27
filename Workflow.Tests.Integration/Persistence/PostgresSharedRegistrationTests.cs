// <copyright file="PostgresSharedRegistrationTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using System.Data.Common;
using Npgsql;
using Testcontainers.PostgreSql;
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
