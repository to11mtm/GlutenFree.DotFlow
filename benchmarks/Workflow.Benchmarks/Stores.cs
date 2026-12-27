namespace Workflow.Benchmarks;

using Microsoft.Data.Sqlite;
using Npgsql;
using Testcontainers.PostgreSql;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Postgres;
using Workflow.Persistence.Sqlite;

/// <summary>An empty database that is gone afterwards.</summary>
internal sealed class Store : IAsyncDisposable
{
    // The image the integration tests use.
    private const string Image = "postgres:15-alpine";

    private readonly PostgreSqlContainer? container;
    private readonly string? path;

    private Store(string kind, IPersistenceProvider? provider, string? connectionString, PostgreSqlContainer? container, string? path)
    {
        this.Kind = kind;
        this.Provider = provider;
        this.ConnectionString = connectionString;
        this.container = container;
        this.path = path;
    }

    public string Kind { get; }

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

            default:
                throw new ArgumentException($"Unknown store '{kind}'. There are none, sqlite, sqlite-serial, sqlite-wal, sqlite-wal-serial, sqlite-wal-serial-batch, postgres, postgres-async and postgres-batch.");
        }
    }

    public async Task ExecuteAsync(string sql)
    {
        await using var connection = this.Connect();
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
        _ when this.container is not null => (long)(await this.QueryAsync("SELECT pg_database_size(current_database())"))[0][0]!,
        _ => new FileInfo(this.path!).Length,
    };

    public async ValueTask DisposeAsync()
    {
        if (this.Provider is not null)
        {
            await this.Provider.DisposeAsync();
        }

        if (this.container is not null)
        {
            NpgsqlConnection.ClearAllPools();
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
        => this.container is null ? new SqliteConnection(this.ConnectionString) : new NpgsqlConnection(this.ConnectionString);
}
