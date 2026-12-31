// <copyright file="ExecutionOwnershipStoreTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using FluentAssertions;
using FluentMigrator.Runner;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Sqlite;
using Workflow.Persistence.Sqlite.Migrations;
using Xunit;

/// <summary>The contract against the in-memory store.</summary>
public sealed class InMemoryExecutionOwnershipStoreTests : ExecutionOwnershipStoreContract
{
    protected override IExecutionOwnershipStore Store { get; } = new InMemoryExecutionOwnershipStore();
}

/// <summary>The contract against SQLite, on a file database so concurrent connections behave like production.</summary>
public sealed class SqliteExecutionOwnershipStoreTests : ExecutionOwnershipStoreContract, IAsyncLifetime
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"ownership-{Guid.NewGuid():N}.db");
    private SqlitePersistenceProvider? _provider;

    protected override IExecutionOwnershipStore Store => _provider!.ExecutionOwnership!;

    public async Task InitializeAsync()
    {
        _provider = new SqlitePersistenceProvider($"Data Source={_path}");
        await _provider.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await _provider!.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }

    [Fact]
    public async Task Updated_at_keeps_the_format_of_the_columns_default()
    {
        var id = Guid.NewGuid();
        await using var conn = new SqliteConnection($"Data Source={_path}");
        await conn.OpenAsync();
        async Task<string> UpdatedAtAsync()
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT updated_at FROM execution_ownership WHERE execution_id = '{id}'";
            return (string)(await cmd.ExecuteScalarAsync())!;
        }

        await Store.TryCreateAsync(id, Guid.NewGuid(), "a", resumable: true);
        var created = await UpdatedAtAsync();
        await Task.Delay(20);
        await Store.TrySaveCheckpointAsync(id, "a", 1, [1]);
        var saved = await UpdatedAtAsync();
        await Task.Delay(20);
        await Store.TryClaimAsync(id, "a", "b");
        var claimed = await UpdatedAtAsync();

        new[] { created, saved, claimed }.Should().OnlyContain(t => System.Text.RegularExpressions.Regex.IsMatch(t, @"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z$"));
        new[] { created, saved, claimed }.Should().BeInAscendingOrder(StringComparer.Ordinal).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Migrations_upgrade_an_existing_database_across_the_numbering_gap()
    {
        var path = Path.Combine(Path.GetTempPath(), $"upgrade-{Guid.NewGuid():N}.db");
        var cs = $"Data Source={path}";
        try
        {
            using (var sp = new ServiceCollection()
                .AddFluentMigratorCore()
                .ConfigureRunner(rb => rb.AddSQLite().WithGlobalConnectionString(cs)
                    .ScanIn(typeof(Migration_001_InitialSchema).Assembly).For.Migrations())
                .BuildServiceProvider())
            {
                sp.GetRequiredService<IMigrationRunner>().MigrateUp(6);
            }

            await SqliteMigrationRunner.RunMigrationsAsync(cs);

            var provider = new SqlitePersistenceProvider(cs);
            (await provider.ExecutionOwnership!.TryCreateAsync(Guid.NewGuid(), Guid.NewGuid(), "a", false)).Should().BeTrue();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }
}
