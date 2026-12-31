// <copyright file="Databases.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests.Store;

using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Data;
using Npgsql;
using Processes.Store;
using Testcontainers.PostgreSql;

/// <summary>One Postgres for all tests, with a database for each.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:16-alpine").WithCommand("-c", "max_connections=1000").Build();
    private int count;

    /// <inheritdoc/>
    public async Task InitializeAsync()
    {
        await this.container.StartAsync();
        await this.RunAsync("CREATE DATABASE pattern");
        await ProcessesDatabase.Postgres(this.At("pattern")).MigrateAsync();
        NpgsqlConnection.ClearAllPools();
    }

    /// <inheritdoc/>
    public Task DisposeAsync() => this.container.DisposeAsync().AsTask();

    /// <summary>Makes a database.</summary>
    /// <param name="empty">Without tables.</param>
    /// <returns>Where it is.</returns>
    public async Task<string> NewAsync(bool empty = false)
    {
        var name = $"t{Interlocked.Increment(ref this.count)}";
        await this.RunAsync($"CREATE DATABASE {name}{(empty ? string.Empty : " TEMPLATE pattern")}");
        return this.At(name);
    }

    private string At(string name) => new NpgsqlConnectionStringBuilder(this.container.GetConnectionString()) { Database = name, MaxPoolSize = 40 }.ConnectionString;

    private async Task RunAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(this.container.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}

/// <summary>The contract on Postgres. Needs Docker.</summary>
/// <param name="postgres">The server.</param>
[Trait("Category", "Docker")]
public sealed class PostgresTaskStoreTests(PostgresFixture postgres) : TaskStoreContract, IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task SeveralServers_CanMakeTheTablesAtOnce()
    {
        var empty = await postgres.NewAsync(empty: true);
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => ProcessesDatabase.Postgres(empty).MigrateAsync())));
    }

    /// <inheritdoc/>
    protected override async Task<ProcessesDatabase> OpenAsync() => ProcessesDatabase.Postgres(await postgres.NewAsync());

    /// <inheritdoc/>
    private protected override async Task<string> PlanAsync(Db db, (string Sql, IReadOnlyList<DbParameter> Parameters) command)
        => string.Join("\n", await db.QueryToListAsync<string>("EXPLAIN " + command.Sql, [.. command.Parameters.Select(p => new DataParameter(p.ParameterName, p.Value))]));
}

/// <summary>The contract on SQLite, with a file for each test.</summary>
public sealed class SqliteTaskStoreTests : TaskStoreContract, IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("processes-");

    [Fact]
    public async Task Readers_DontWaitForAWriter()
    {
        var database = await this.OpenAsync();
        var writing = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        var write = database.WriteAsync(
            async db =>
            {
                await db.InsertAsync(new SubjectRow { Tenant = "t", Type = "t", Subject = "s" });
                writing.SetResult();
                await finish.Task;
                return 0;
            },
            default);
        await writing.Task;

        (await database.ReadAsync(db => db.Subjects.CountAsync()).WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(0);
        finish.SetResult();
        await write;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        this.folder.Delete(recursive: true);
    }

    /// <inheritdoc/>
    protected override async Task<ProcessesDatabase> OpenAsync()
    {
        var database = ProcessesDatabase.Sqlite(Path.Combine(this.folder.FullName, "tasks.db"));
        await database.MigrateAsync();
        return database;
    }

    /// <inheritdoc/>
    private protected override async Task<string> PlanAsync(Db db, (string Sql, IReadOnlyList<DbParameter> Parameters) command)
        => string.Join("\n", await db.QueryToListAsync(r => r.GetString(3), "EXPLAIN QUERY PLAN " + command.Sql, [.. command.Parameters.Select(p => new DataParameter(p.ParameterName, p.Value))]));
}
