// <copyright file="SqlServerMigrationRunner.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer;

using System.Data;
using FluentMigrator.Runner;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Persistence.SqlServer.Migrations;

/// <summary>Runs FluentMigrator migrations against a SQL Server database.</summary>
public static class SqlServerMigrationRunner
{
    // Fixed: every version of the app must use the same name.
    private const string MigrationLock = "DotFlow migrations";

    /// <summary>Runs all pending migrations.</summary>
    /// <remarks>
    /// Holds an application lock meanwhile: servers that start together would otherwise apply the same migration twice, and all but one
    /// would crash. The lock belongs to the session, so it is freed even if this process dies.
    /// </remarks>
    /// <param name="connectionString">The connection string. The database has to exist.</param>
    /// <param name="release">Which SQL Server it is.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that ends when the database is up to date.</returns>
    public static async Task RunMigrationsAsync(string connectionString, SqlServerRelease release = SqlServerRelease.Auto, CancellationToken ct = default)
    {
        // Unpooled, so closing it ends the session and frees the lock.
        var lockConnectionString = new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;
        await using var connection = new SqlConnection(lockConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using (var acquire = connection.CreateCommand())
        {
            acquire.CommandText = "sp_getapplock";
            acquire.CommandType = CommandType.StoredProcedure;
            acquire.CommandTimeout = 0; // another server may be running a long migration
            acquire.Parameters.AddWithValue("@Resource", MigrationLock);
            acquire.Parameters.AddWithValue("@LockMode", "Exclusive");
            acquire.Parameters.AddWithValue("@LockOwner", "Session");
            acquire.Parameters.AddWithValue("@LockTimeout", -1);
            var result = acquire.Parameters.Add("@Result", SqlDbType.Int);
            result.Direction = ParameterDirection.ReturnValue;
            await acquire.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            // It reports a failure here instead of raising an error.
            if (result.Value is not (int and >= 0))
            {
                throw new InvalidOperationException($"The lock for migrations couldn't be taken (sp_getapplock: {result.Value}).");
            }
        }

        var json = await JsonTypeAsync(connection, release, ct).ConfigureAwait(false);
        using var services = BuildMigratorServices(connectionString, json);
        services.GetRequiredService<IMigrationRunner>().MigrateUp();
    }

    /// <summary>Rolls back the last applied migration.</summary>
    /// <param name="connectionString">The connection string.</param>
    /// <returns>A task that ends when it is done.</returns>
    public static Task RollbackLastMigrationAsync(string connectionString)
    {
        using var services = BuildMigratorServices(connectionString, JsonColumnType.Text);
        services.GetRequiredService<IMigrationRunner>().Rollback(1);
        return Task.CompletedTask;
    }

    // Asks for the type and not for a version: Azure SQL has it too, and counts its versions differently.
    private static async Task<JsonColumnType> JsonTypeAsync(SqlConnection connection, SqlServerRelease release, CancellationToken ct)
    {
        if (release is SqlServerRelease.Sql2019 or SqlServerRelease.Sql2022)
        {
            return JsonColumnType.Text;
        }

        await using var ask = connection.CreateCommand();
        ask.CommandText = "SELECT COUNT(*) FROM sys.types WHERE name = 'json' AND is_user_defined = 0";
        if ((int)(await ask.ExecuteScalarAsync(ct).ConfigureAwait(false))! > 0)
        {
            return JsonColumnType.Native;
        }

        return release == SqlServerRelease.Auto
            ? JsonColumnType.Text
            : throw new InvalidOperationException($"This server ({connection.ServerVersion}) has no json type, so it isn't SQL Server 2025. Choose its version, or auto.");
    }

    private static ServiceProvider BuildMigratorServices(string connectionString, JsonColumnType json)
        => new ServiceCollection()
            .AddSingleton(json)
            .AddFluentMigratorCore()
            .ConfigureRunner(rb => rb
                .AddSqlServer2016()
                .WithGlobalConnectionString(connectionString)
                .ScanIn(typeof(Migration_001_InitialSchema).Assembly).For.Migrations())
            .AddLogging(lb => lb.AddFluentMigratorConsole())
            .BuildServiceProvider();
}
