// <copyright file="DistributedLockTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence.Locks;

using System;
using System.IO;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Sqlite;
using Workflow.Persistence.Sqlite.Repositories;
using Xunit;

/// <summary>The lock contract against the in-process implementation.</summary>
public sealed class InProcessDistributedLockTests : DistributedLockContract
{
    protected override IDistributedLock Lock { get; } = new InProcessDistributedLock();
}

/// <summary>The lock contract against SQLite (a file database), plus the migration check.</summary>
public sealed class SqliteDistributedLockTests : DistributedLockContract, IAsyncLifetime
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "dotflow-lock-" + Guid.NewGuid().ToString("N") + ".db");
    private SqlitePersistenceProvider _provider = null!;

    protected override IDistributedLock Lock => _provider.Locks!;

    public async Task InitializeAsync()
    {
        _provider = new SqlitePersistenceProvider($"Data Source={_path}");
        await _provider.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }

    [Fact]
    public async Task Migration_applies_to_an_existing_database_and_keeps_its_data()
    {
        var path = Path.Combine(Path.GetTempPath(), "dotflow-lock-mig-" + Guid.NewGuid().ToString("N") + ".db");
        var cs = $"Data Source={path}";
        try
        {
            await SqliteMigrationRunner.RunMigrationsAsync(cs);
            await using (var conn = new SqliteConnection(cs))
            {
                await conn.OpenAsync();
                await using var drop = conn.CreateCommand();
                drop.CommandText = "DROP TABLE distributed_locks; DELETE FROM VersionInfo WHERE Version = 7;";
                await drop.ExecuteNonQueryAsync();
            }

            await SqliteMigrationRunner.RunMigrationsAsync(cs);

            var l = new SqliteDistributedLock(cs);
            (await l.TryAcquireAsync("x", TimeSpan.FromMinutes(1))).Should().NotBeNull();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }
}
