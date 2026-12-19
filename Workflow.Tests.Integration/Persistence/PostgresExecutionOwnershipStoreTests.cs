// <copyright file="PostgresExecutionOwnershipStoreTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using FluentAssertions;
using FluentMigrator.Runner;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Postgres;
using Workflow.Persistence.Postgres.Migrations;
using Workflow.Tests.Persistence;
using Xunit;

/// <summary>One Postgres container shared by the contract tests.</summary>
public sealed class PostgresOwnershipFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:15-alpine")
        .WithDatabase("workflow_test")
        .WithUsername("test")
        .WithPassword("test")
        .Build();

    public PostgresPersistenceProvider Provider { get; private set; } = null!;

    public string ConnectionString => _container.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        Provider = new PostgresPersistenceProvider(ConnectionString);
        await Provider.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await Provider.DisposeAsync();
        await _container.DisposeAsync();
    }
}

/// <summary>The contract against Postgres.</summary>
[Trait("Category", "Integration")]
public sealed class PostgresExecutionOwnershipStoreTests : ExecutionOwnershipStoreContract, IClassFixture<PostgresOwnershipFixture>
{
    private readonly PostgresOwnershipFixture _fixture;

    public PostgresExecutionOwnershipStoreTests(PostgresOwnershipFixture fixture) => _fixture = fixture;

    protected override IExecutionOwnershipStore Store => _fixture.Provider.ExecutionOwnership!;

    [Fact]
    public async Task Migrations_upgrade_an_existing_database_across_the_numbering_gap()
    {
        var container = new PostgreSqlBuilder().WithImage("postgres:15-alpine").Build();
        await container.StartAsync();
        try
        {
            var cs = container.GetConnectionString();
            using (var sp = new ServiceCollection()
                .AddFluentMigratorCore()
                .ConfigureRunner(rb => rb.AddPostgres().WithGlobalConnectionString(cs)
                    .ScanIn(typeof(Migration_001_InitialSchema).Assembly).For.Migrations())
                .BuildServiceProvider())
            {
                sp.GetRequiredService<IMigrationRunner>().MigrateUp(4);
            }

            await PostgresMigrationRunner.RunMigrationsAsync(cs);

            var provider = new PostgresPersistenceProvider(cs);
            (await provider.ExecutionOwnership!.TryCreateAsync(Guid.NewGuid(), Guid.NewGuid(), "a", false)).Should().BeTrue();
        }
        finally
        {
            await container.DisposeAsync();
        }
    }
}
