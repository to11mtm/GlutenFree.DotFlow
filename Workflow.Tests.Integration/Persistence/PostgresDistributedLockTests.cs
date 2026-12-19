// <copyright file="PostgresDistributedLockTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using System.Threading.Tasks;
using FluentAssertions;
using Npgsql;
using Testcontainers.PostgreSql;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Postgres;
using Workflow.Persistence.Postgres.Repositories;
using Workflow.Tests.Persistence.Locks;
using Xunit;

/// <summary>The lock contract against Postgres, plus the migration check.</summary>
[Trait("Category", "Integration")]
public sealed class PostgresDistributedLockTests : DistributedLockContract, IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:15-alpine")
        .WithDatabase("lock_test")
        .WithUsername("test")
        .WithPassword("test")
        .Build();

    private PostgresPersistenceProvider _provider = null!;

    protected override IDistributedLock Lock => _provider.Locks!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        _provider = new PostgresPersistenceProvider(_container.GetConnectionString());
        await _provider.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _container.DisposeAsync();
    }

    [Fact]
    public async Task Migration_applies_to_an_existing_database()
    {
        var cs = _container.GetConnectionString();
        await using (var conn = new NpgsqlConnection(cs))
        {
            await conn.OpenAsync();
            await using var drop = conn.CreateCommand();
            drop.CommandText = "DROP TABLE distributed_locks; DELETE FROM \"VersionInfo\" WHERE \"Version\" = 5;";
            await drop.ExecuteNonQueryAsync();
        }

        await PostgresMigrationRunner.RunMigrationsAsync(cs);

        (await new PostgresDistributedLock(cs).TryAcquireAsync("x", System.TimeSpan.FromMinutes(1))).Should().NotBeNull();
    }
}
