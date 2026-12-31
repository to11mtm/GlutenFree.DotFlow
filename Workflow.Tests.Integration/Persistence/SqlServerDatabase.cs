// <copyright file="SqlServerDatabase.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;
using Workflow.Persistence.SqlServer;
using Xunit;

/// <summary>
/// A database of its own for each test class. The servers are shared by all of them, because each takes a while to start and 1 to 2 GB of memory.
/// </summary>
public abstract class SqlServerDatabase : IAsyncLifetime
{
    private static readonly ConcurrentDictionary<string, Lazy<Task<MsSqlContainer>>> Servers = new();

    private readonly string image;
    private readonly bool snapshot;

    protected SqlServerDatabase(string image, bool snapshot) => (this.image, this.snapshot) = (image, snapshot);

    public SqlServerPersistenceProvider Provider { get; private set; } = null!;

    public string ConnectionString => this.Provider.ConnectionString;

    public async Task InitializeAsync()
    {
        this.Provider = new SqlServerPersistenceProvider(await this.NewDatabaseAsync());
        await this.Provider.InitializeAsync();
    }

    public async Task DisposeAsync() => await this.Provider.DisposeAsync(); // the server ends with the tests

    /// <summary>Makes a database without tables.</summary>
    /// <returns>Its connection string.</returns>
    public async Task<string> NewDatabaseAsync()
    {
        var server = await Servers.GetOrAdd(this.image, i => new Lazy<Task<MsSqlContainer>>(() => StartAsync(i))).Value;
        var name = $"d{Guid.NewGuid():N}";
        await ExecuteAsync(server.GetConnectionString(), $"CREATE DATABASE {name}; ALTER DATABASE {name} SET READ_COMMITTED_SNAPSHOT {(this.snapshot ? "ON" : "OFF")};");
        return new SqlConnectionStringBuilder(server.GetConnectionString()) { InitialCatalog = name }.ConnectionString;
    }

    public Task ExecuteAsync(string sql) => ExecuteAsync(this.ConnectionString, sql);

    public Task<object?> ScalarAsync(string sql) => ScalarAsync(this.ConnectionString, sql);

    public static async Task ExecuteAsync(string connectionString, string sql) => await ScalarAsync(connectionString, sql);

    public static async Task<object?> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    private static async Task<MsSqlContainer> StartAsync(string image)
    {
        var container = new MsSqlBuilder().WithImage(image).Build();
        await container.StartAsync();
        return container;
    }
}

/// <summary>All JSON as text, and as a server of one's own is set up: reads wait for writes.</summary>
/// <remarks><c>DOTFLOW_SQLSERVER_IMAGE</c> replaces the image, to test with SQL Server 2019 for example.</remarks>
public sealed class SqlServerWithText : SqlServerDatabase
{
    public SqlServerWithText()
        : base(Environment.GetEnvironmentVariable("DOTFLOW_SQLSERVER_IMAGE") ?? "mcr.microsoft.com/mssql/server:2022-latest", snapshot: false)
    {
    }
}

/// <summary>The server's JSON type for lists of names, and as Azure SQL is set up: reads don't wait.</summary>
public sealed class SqlServerWithJson : SqlServerDatabase
{
    public SqlServerWithJson()
        : base("mcr.microsoft.com/mssql/server:2025-latest", snapshot: true)
    {
    }
}
