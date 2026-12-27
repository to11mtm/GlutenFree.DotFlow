// <copyright file="WorkflowDataConnectionFactory.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data;

using LinqToDB;
using LinqToDB.DataProvider.SqlServer;
using Microsoft.Data.SqlClient;

/// <summary>Creates <see cref="WorkflowDataConnection"/> instances for SQL Server, and runs the calls of the stores.</summary>
public sealed class WorkflowDataConnectionFactory
{
    private const int DeadlockVictim = 1205;
    private const int Attempts = 4;

    private readonly DataOptions _options;

    /// <summary>Initializes a new instance of the <see cref="WorkflowDataConnectionFactory"/> class.</summary>
    /// <param name="connectionString">The connection string.</param>
    /// <param name="release">Which SQL Server it is.</param>
    public WorkflowDataConnectionFactory(string connectionString, SqlServerRelease release = SqlServerRelease.Auto)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var version = release switch
        {
            SqlServerRelease.Sql2019 => SqlServerVersion.v2019,
            SqlServerRelease.Sql2022 => SqlServerVersion.v2022,
            SqlServerRelease.Sql2025 => SqlServerVersion.v2025,
            _ => SqlServerVersion.AutoDetect,
        };

        _options = new DataOptions().UseSqlServer(connectionString, version, SqlServerProvider.MicrosoftDataSqlClient);
    }

    /// <summary>Creates a new <see cref="WorkflowDataConnection"/>.</summary>
    /// <returns>The connection.</returns>
    public WorkflowDataConnection Create() => new(_options);

    /// <summary>
    /// Runs one call of a store on a connection of its own, again if the server chose it to end a deadlock. Then the server has undone
    /// all of it. Unlike in Postgres that can also happen to a single statement, even to one that only reads.
    /// </summary>
    /// <typeparam name="T">The answer.</typeparam>
    /// <param name="call">
    /// The call. It has one transaction, or changes something with its first statement at most: what it committed isn't undone.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The answer of the call.</returns>
    public async Task<T> RunAsync<T>(Func<WorkflowDataConnection, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var db = Create();
                return await call(db).ConfigureAwait(false);
            }
            catch (SqlException ex) when (ex.Number == DeadlockVictim && attempt < Attempts)
            {
                await Task.Delay(Random.Shared.Next(10, 50 * attempt), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Like <see cref="RunAsync{T}"/>, for a call without an answer.</summary>
    /// <param name="call">The call.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that ends with the call.</returns>
    public Task RunAsync(Func<WorkflowDataConnection, Task> call, CancellationToken ct)
        => RunAsync(
            async db =>
            {
                await call(db).ConfigureAwait(false);
                return true;
            },
            ct);
}
