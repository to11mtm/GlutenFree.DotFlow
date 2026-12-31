// <copyright file="PostgresMigrationRaceTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Npgsql;
using Testcontainers.PostgreSql;
using Workflow.Persistence.Postgres;
using Xunit;

/// <summary>Cluster nodes that start together all migrate the same database.</summary>
[Trait("Category", "Integration")]
public sealed class PostgresMigrationRaceTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:15-alpine")
        .WithDatabase("race_test")
        .WithUsername("test")
        .WithPassword("test")
        .Build();

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    [Fact]
    public async Task Nodes_starting_together_on_an_empty_database_all_succeed()
    {
        var cs = _container.GetConnectionString();

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => PostgresMigrationRunner.RunMigrationsAsync(cs))));

        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT count(*) - count(DISTINCT \"Version\") FROM \"VersionInfo\"";
        (await cmd.ExecuteScalarAsync()).Should().Be(0L, "each migration is applied once");
    }
}