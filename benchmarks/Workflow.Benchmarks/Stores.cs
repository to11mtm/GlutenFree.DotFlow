namespace Workflow.Benchmarks;

using DotNet.Testcontainers.Containers;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Npgsql;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Postgres;
using Workflow.Persistence.Sqlite;
using Workflow.Persistence.SqlServer;

/// <summary>An empty database that is gone afterwards.</summary>
internal sealed class Store : IAsyncDisposable
{
    // The image the integration tests use.
    private const string Image = "postgres:15-alpine";

    private readonly IContainer? container;
    private readonly string? path;

    private Store(string kind, IPersistenceProvider? provider, string? connectionString, IContainer? container, string? path)
    {
        this.Kind = kind;
        this.Provider = provider;
        this.ConnectionString = connectionString;
        this.container = container;
        this.path = path;
    }

    public string Kind { get; }

    public bool IsPostgres => this.Provider is PostgresPersistenceProvider;

    public bool IsSqlServer => this.Provider is SqlServerPersistenceProvider;

    /// <summary>The benchmark lets the writes of the history through one at a time. The product doesn't.</summary>
    public bool OneWriter { get; private init; }

    /// <summary>The benchmark saves the node records of all runs together, see <see cref="NodeBatches"/>. The product doesn't.</summary>
    public bool Batches { get; private init; }

    public IPersistenceProvider? Provider { get; }

    public string? ConnectionString { get; }

    /// <summary>
    /// none, sqlite (a file) or postgres. Two that show what a change would bring: sqlite-wal has write-ahead logging, which the
    /// product doesn't switch on, and with "-serial" behind it the writes of the history also queue up in this process.
    /// "-batch" at the end: node records are saved together. postgres-async: commits don't wait for the disk.
    /// sqlserver is 2022 as it comes. In the name can also be the version (sqlserver-2019, sqlserver-2025), and at the end "-snapshot" for a
    /// database with READ_COMMITTED_SNAPSHOT, which our documentation recommends.
    /// </summary>
    public static async Task<Store> OpenAsync(string kind)
    {
        switch (kind)
        {
            case "none":
                return new Store(kind, null, null, null, null);

            case "sqlite" or "sqlite-wal" or "sqlite-serial" or "sqlite-wal-serial" or "sqlite-wal-serial-batch":
                var path = Path.Combine(Environment.GetEnvironmentVariable("DOTFLOW_BENCH_DIR") ?? Path.GetTempPath(), $"dotflow-bench-{Guid.NewGuid():N}.db");
                var sqlite = new SqlitePersistenceProvider($"Data Source={path}");
                await Quietly(() => sqlite.InitializeAsync());
                var file = new Store(kind, sqlite, sqlite.ConnectionString, null, path) { OneWriter = kind.Contains("-serial", StringComparison.Ordinal), Batches = kind.EndsWith("-batch", StringComparison.Ordinal) };
                if (kind.StartsWith("sqlite-wal", StringComparison.Ordinal))
                {
                    await file.ExecuteAsync("PRAGMA journal_mode=WAL;"); // stays with the file
                }

                return file;

            case "postgres" or "postgres-batch" or "postgres-async":
                var container = new PostgreSqlBuilder()
                    .WithImage(Image)
                    .WithLogger(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
                    .WithDatabase("bench")
                    .WithUsername("bench")
                    .WithPassword("bench")
                    .WithCommand("-c", "shared_preload_libraries=pg_stat_statements")
                    .Build();
                await container.StartAsync();
                var postgres = new PostgresPersistenceProvider(container.GetConnectionString());
                await Quietly(() => postgres.InitializeAsync());
                var store = new Store(kind, postgres, postgres.ConnectionString, container, null) { Batches = kind.EndsWith("-batch", StringComparison.Ordinal) };
                if (kind == "postgres-async")
                {
                    await store.ExecuteAsync("ALTER DATABASE bench SET synchronous_commit = off;");
                    NpgsqlConnection.ClearAllPools();
                }

                await store.ExecuteAsync("CREATE EXTENSION pg_stat_statements;");
                return store;

            case "sqlserver" or "sqlserver-snapshot" or "sqlserver-2019" or "sqlserver-2019-snapshot" or "sqlserver-2025" or "sqlserver-2025-snapshot":
                var version = kind.Contains("2019", StringComparison.Ordinal) ? "2019" : kind.Contains("2025", StringComparison.Ordinal) ? "2025" : "2022";
                var server = new MsSqlBuilder()
                    .WithImage($"mcr.microsoft.com/mssql/server:{version}-latest")
                    .WithLogger(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
                    .Build();
                await server.StartAsync();
                await ExecuteAsync(
                    new SqlConnection(server.GetConnectionString()),
                    $"CREATE DATABASE bench; ALTER DATABASE bench SET READ_COMMITTED_SNAPSHOT {(kind.EndsWith("-snapshot", StringComparison.Ordinal) ? "ON" : "OFF")};");
                var sqlServer = new SqlServerPersistenceProvider(new SqlConnectionStringBuilder(server.GetConnectionString()) { InitialCatalog = "bench" }.ConnectionString);
                await Quietly(() => sqlServer.InitializeAsync());
                return new Store(kind, sqlServer, sqlServer.ConnectionString, server, null);

            default:
                throw new ArgumentException($"Unknown store '{kind}'. There are none, sqlite, sqlite-serial, sqlite-wal, sqlite-wal-serial, sqlite-wal-serial-batch, postgres, postgres-async, postgres-batch, and sqlserver with -2019 or -2025 and -snapshot behind it.");
        }
    }

    public Task ExecuteAsync(string sql) => ExecuteAsync(this.Connect(), sql);

    private static async Task ExecuteAsync(System.Data.Common.DbConnection to, string sql)
    {
        await using var connection = to;
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 600;
        await command.ExecuteNonQueryAsync();
    }

    public async Task<List<object?[]>> QueryAsync(string sql)
    {
        await using var connection = this.Connect();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 600;
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<object?[]>();
        while (await reader.ReadAsync())
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }

    /// <summary>The size of the database on disk.</summary>
    public async Task<long> BytesAsync() => this.Kind switch
    {
        "none" => 0,
        _ when this.IsSqlServer => (long)(await this.QueryAsync("SELECT SUM(reserved_page_count) * 8192 FROM sys.dm_db_partition_stats"))[0][0]!,
        _ when this.IsPostgres => (long)(await this.QueryAsync("SELECT pg_database_size(current_database())"))[0][0]!,
        _ => new FileInfo(this.path!).Length,
    };

    /// <summary>How many deadlocks SQL Server has ended since it started; null for other stores. Each is a call that ran again.</summary>
    public async Task<long?> DeadlocksAsync() => this.IsSqlServer
        ? (long)(await this.QueryAsync("SELECT cntr_value FROM sys.dm_os_performance_counters WHERE counter_name = 'Number of Deadlocks/sec' AND instance_name = '_Total'"))[0][0]!
        : null;

    public async ValueTask DisposeAsync()
    {
        if (this.Provider is not null)
        {
            await this.Provider.DisposeAsync();
        }

        if (this.container is not null)
        {
            NpgsqlConnection.ClearAllPools();
            SqlConnection.ClearAllPools();
            await this.container.DisposeAsync();
        }

        if (this.path is not null)
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in new[] { this.path, this.path + "-wal", this.path + "-shm", this.path + "-journal" })
            {
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                {
                    // It is in the temp folder.
                }
            }
        }
    }

    // The migrations write a page of console output.
    private static async Task Quietly(Func<Task> action)
    {
        var console = Console.Out;
        Console.SetOut(TextWriter.Null);
        try
        {
            await action();
        }
        finally
        {
            Console.SetOut(console);
        }
    }

    private System.Data.Common.DbConnection Connect()
        => this.IsPostgres ? new NpgsqlConnection(this.ConnectionString)
            : this.IsSqlServer ? new SqlConnection(this.ConnectionString)
            : new SqliteConnection(this.ConnectionString);
}
