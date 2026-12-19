// <copyright file="PostgresMigrationRunner.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres;

using FluentMigrator.Runner;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Workflow.Persistence.Postgres.Migrations;

/// <summary>
/// 🔄 Runs FluentMigrator migrations against a PostgreSQL database~ ✨💖
/// </summary>
public static class PostgresMigrationRunner
{
    // Arbitrary but fixed: every version of the app must use the same key.
    private const long MigrationLockKey = 0x446F74466C6F77; // "DotFlow"

    /// <summary>
    /// Runs all pending migrations against the given connection string~ 🚀.
    /// </summary>
    /// <remarks>
    /// Holds a Postgres advisory lock meanwhile: cluster nodes that start together would otherwise apply
    /// the same migration twice, and all but one would crash. The lock belongs to the session, so it is
    /// freed even if this process dies.
    /// </remarks>
    /// <param name="connectionString">The Postgres connection string.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task RunMigrationsAsync(string connectionString, CancellationToken ct = default)
    {
        // Unpooled, so closing it ends the session and frees the lock.
        var lockConnectionString = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;
        await using var lockConnection = new NpgsqlConnection(lockConnectionString);
        await lockConnection.OpenAsync(ct).ConfigureAwait(false);
        await using (var acquire = lockConnection.CreateCommand())
        {
            acquire.CommandText = "SELECT pg_advisory_lock(@key)";
            acquire.CommandTimeout = 0; // another node may be running a long migration
            acquire.Parameters.AddWithValue("key", MigrationLockKey);
            await acquire.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        using var serviceProvider = BuildMigratorServices(connectionString);
        var runner = serviceProvider.GetRequiredService<IMigrationRunner>();
        runner.MigrateUp();
    }

    /// <summary>
    /// Rolls back the last applied migration~ ⏪.
    /// </summary>
    /// <param name="connectionString">The Postgres connection string.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task RollbackLastMigrationAsync(string connectionString, CancellationToken ct = default)
    {
        using var serviceProvider = BuildMigratorServices(connectionString);
        var runner = serviceProvider.GetRequiredService<IMigrationRunner>();
        runner.Rollback(1);
        return Task.CompletedTask;
    }

    private static ServiceProvider BuildMigratorServices(string connectionString)
    {
        return new ServiceCollection()
            .AddFluentMigratorCore()
            .ConfigureRunner(rb => rb
                .AddPostgres()
                .WithGlobalConnectionString(connectionString)
                .ScanIn(typeof(Migration_001_InitialSchema).Assembly).For.Migrations())
            .AddLogging(lb => lb.AddFluentMigratorConsole())
            .BuildServiceProvider();
    }
}

