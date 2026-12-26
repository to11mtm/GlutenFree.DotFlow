// <copyright file="PostgresCompletionNoticesTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using System.Threading.Tasks;
using Npgsql;
using Testcontainers.PostgreSql;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Postgres;
using Workflow.Tests.Persistence;
using Xunit;

/// <summary>The contract against Postgres. One container serves all its tests.</summary>
[Trait("Category", "Integration")]
public sealed class PostgresCompletionNoticesTests : CompletionNoticesContract, IClassFixture<PostgresCompletionNoticesTests.Database>
{
    private readonly Database database;

    public PostgresCompletionNoticesTests(Database database) => this.database = database;

    protected override IPersistenceProvider Provider => this.database.Provider;

    protected override async Task ExecuteSqlAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(this.database.Provider.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public sealed class Database : IAsyncLifetime
    {
        private readonly PostgreSqlContainer container = new PostgreSqlBuilder()
            .WithImage("postgres:15-alpine")
            .WithDatabase("notices_test")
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
