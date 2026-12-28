// <copyright file="SqliteMigrationRunner.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite;

using FluentMigrator.Runner;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Persistence.Sqlite.Migrations;

/// <summary>
/// 🔄 Runs FluentMigrator migrations against a SQLite database~ ✨💖
/// </summary>
public static class SqliteMigrationRunner
{
    /// <summary>
    /// Runs all pending migrations against the given connection string~ 🚀.
    /// </summary>
    /// <param name="connectionString">The SQLite connection string.</param>
    /// <param name="ct">Cancellation token (not used by synchronous FluentMigrator, provided for API consistency).</param>
    public static Task RunMigrationsAsync(string connectionString, CancellationToken ct = default)
    {
        using var serviceProvider = BuildMigratorServices(connectionString);
        var runner = serviceProvider.GetRequiredService<IMigrationRunner>();
        runner.MigrateUp();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Rolls back the last applied migration~ ⏪.
    /// </summary>
    /// <param name="connectionString">The SQLite connection string.</param>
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
                .AddSQLite()
                .WithGlobalConnectionString(connectionString)
                .ScanIn(typeof(Migration_001_InitialSchema).Assembly).For.Migrations())
            .AddLogging(lb => lb.AddFluentMigratorConsole())
            .BuildServiceProvider();
    }
}

