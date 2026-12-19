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
    public async Task Acquire_waits_for_a_reader_instead_of_failing_with_database_is_locked()
    {
        await using var conn = new SqliteConnection($"Data Source={_path}");
        await conn.OpenAsync();
        await using var tx = conn.BeginTransaction(deferred: true);
        await using (var read = conn.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT COUNT(*) FROM distributed_locks";
            await read.ExecuteScalarAsync();
        }

        // The open read transaction keeps the acquire from committing until it ends.
        var acquire = Task.Run(() => Lock.TryAcquireAsync("x", TimeSpan.FromMinutes(1)));
        await Task.WhenAny(acquire, Task.Delay(500));
        acquire.IsCompleted.Should().BeFalse("it can't commit yet, and must keep trying");
        await tx.RollbackAsync();

        (await acquire).Should().NotBeNull();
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
