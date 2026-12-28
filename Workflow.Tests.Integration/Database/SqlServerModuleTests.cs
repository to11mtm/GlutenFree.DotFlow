// <copyright file="SqlServerModuleTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Database;

using System.Collections.Concurrent;
using FluentAssertions;
using LanguageExt;
using LinqToDB.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Database.Abstractions;
using Workflow.Modules.Database.Builtin;
using Workflow.Modules.Database.Catalog;
using Workflow.Modules.Database.Configuration;
using Workflow.Modules.Database.Connections;
using Workflow.Modules.Database.Linq.Abstractions;
using Workflow.Modules.Database.Linq.Builtin;
using Workflow.Modules.Database.Linq.Compilation;
using Workflow.Modules.Database.Linq.Execution;
using Workflow.Modules.Database.Models;
using Workflow.Modules.Database.Providers;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Tests.Integration.Persistence;
using Xunit;

/// <summary>The database modules with SQL Server.</summary>
[Trait("Category", "Integration")]
public sealed class SqlServerModuleTests(SqlServerWithText server) : IClassFixture<SqlServerWithText>, IAsyncLifetime
{
    private const string ConnId = "Shop";

    private readonly LinqQueryModule linq = new();
    private readonly InMemoryBlobStore blobStore = new();
    private readonly HmacLinqAssemblySigner signer = new(new EphemeralLinqHmacKeyProvider());
    private string connection = null!;
    private string provider = "sqlserver";

    public async Task InitializeAsync()
    {
        this.connection = await server.NewDatabaseAsync();
        await this.SqlAsync(
            """
            CREATE TABLE customers (id INT PRIMARY KEY, name NVARCHAR(100));
            CREATE TABLE orders (id INT IDENTITY PRIMARY KEY, customer_id INT NOT NULL CONSTRAINT fk_orders_customer REFERENCES customers(id) ON DELETE CASCADE, total DECIMAL(12,4) NOT NULL, placed DATETIMEOFFSET NULL);
            INSERT INTO customers VALUES (1, N'alice'), (2, N'bob 🌸');
            INSERT INTO orders (customer_id, total) VALUES (1, 10), (1, 20), (2, 30);
            """);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData("sqlserver")]
    [InlineData("sqlserver-2019")]
    [InlineData("sqlserver-2022")]
    public async Task A_query_finds_rows_whichever_version_is_named(string key)
    {
        this.provider = key;

        var result = await this.RunAsync(new DatabaseQueryModule(), new()
        {
            ["query"] = "SELECT c.name, COUNT(*) AS n, SUM(o.total) AS total FROM customers c JOIN orders o ON o.customer_id = c.id WHERE c.name = @name GROUP BY c.name",
            ["parameters"] = new Dictionary<string, object?> { ["name"] = "bob 🌸" },
        });

        result.Success.Should().BeTrue(result.ErrorMessage);
        var row = ((IEnumerable<IReadOnlyDictionary<string, object?>>)result.Outputs["rows"]!).Single();
        (row["name"], row["n"], row["total"]).Should().Be(("bob 🌸", 1, 30m));
    }

    [Theory]
    [InlineData("INSERT INTO orders (customer_id, total) VALUES (@customer, 1)")]
    [InlineData("INSERT INTO orders (customer_id, total) VALUES (@customer, 1); -- with a comment")]
    [InlineData("INSERT INTO orders (customer_id, total) OUTPUT INSERTED.id VALUES (@customer, 1)")]
    public async Task An_insert_tells_the_new_id(string command)
    {
        var result = await this.ExecuteAsync(command, new() { ["customer"] = 2 }, expectsId: true);

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.Outputs["affectedRows"].Should().Be(1);
        Convert.ToInt64(result.Outputs["lastInsertId"]).Should().Be(4);
    }

    [Fact]
    public async Task A_command_without_a_new_id_tells_only_how_many_rows()
    {
        var update = await this.ExecuteAsync("UPDATE orders SET total = total + 1 WHERE customer_id = @customer", new() { ["customer"] = 1 }, expectsId: true);

        update.Outputs["affectedRows"].Should().Be(2);
        update.Outputs["lastInsertId"].Should().BeNull();
        (await this.ExecuteAsync("DELETE FROM customers WHERE id = 1")).Outputs["affectedRows"].Should().Be(1);
    }

    [Fact]
    public async Task An_error_says_which_constraint_it_was()
    {
        var result = await this.ExecuteAsync("INSERT INTO orders (customer_id, total) VALUES (99, 1)");

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("fk_orders_customer").And.Contain("[sqlServerError=547]");
    }

    [Fact]
    public async Task A_transaction_is_saved_completely_or_not_at_all()
    {
        const string Raise = "UPDATE orders SET total = total + 100 WHERE id = 1";

        (await this.TransactionAsync("ReadCommitted", Raise, "INSERT INTO customers VALUES (1, N'again')")).Outputs["success"].Should().Be(false);
        (await this.SqlAsync("SELECT total FROM orders WHERE id = 1")).Should().Be(10m);

        foreach (var isolation in new[] { "ReadCommitted", "RepeatableRead", "Serializable" })
        {
            (await this.TransactionAsync(isolation, Raise)).Outputs["success"].Should().Be(true, isolation);
        }

        (await this.SqlAsync("SELECT total FROM orders WHERE id = 1")).Should().Be(310m);
    }

    [Fact]
    public async Task Snapshot_isolation_is_used_where_the_database_allows_it()
    {
        const string Look = "INSERT INTO customers SELECT 10, CONVERT(NVARCHAR(10), transaction_isolation_level) FROM sys.dm_exec_sessions WHERE session_id = @@SPID";

        var refused = await this.TransactionAsync("Snapshot", "UPDATE orders SET total = 0");
        await this.SqlAsync("ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON");
        var allowed = await this.TransactionAsync("Snapshot", Look);

        refused.Outputs["success"].Should().Be(false);
        ((DbOperationError)refused.Outputs["error"]!).Message.Should().Contain("3952");
        allowed.Outputs["success"].Should().Be(true);
        (await this.SqlAsync("SELECT name FROM customers WHERE id = 10")).Should().Be("5", "that is snapshot");
    }

    [Fact]
    public async Task Many_rows_are_inserted_in_statements_of_an_allowed_size()
    {
        var rows = Enumerable.Range(100, 5000).Select(i => (object)new Dictionary<string, object?> { ["id"] = i, ["name"] = $"c{i}" }).ToArray();

        // More rows than one VALUES takes, and more parameters than one statement does.
        var result = await this.BulkAsync("customers", rows, batchSize: 5000);

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.Outputs["insertedCount"].Should().Be(5000);
        (await this.SqlAsync("SELECT COUNT(*) FROM customers")).Should().Be(5002);

        var narrow = await this.BulkAsync("customers", Enumerable.Range(10_000, 1500).Select(i => (object)new Dictionary<string, object?> { ["id"] = i }).ToArray(), batchSize: 1500);
        narrow.Success.Should().BeTrue(narrow.ErrorMessage);
    }

    [Fact]
    public async Task Inserted_rows_can_tell_their_new_ids_and_values_stay_exact()
    {
        var at = new DateTimeOffset(2026, 7, 16, 10, 30, 0, TimeSpan.FromHours(2)).AddTicks(1234567);
        var rows = new object[]
        {
            new Dictionary<string, object?> { ["customer_id"] = 1, ["total"] = 1234.5678m, ["placed"] = at },
            new Dictionary<string, object?> { ["customer_id"] = 2, ["total"] = 1m, ["placed"] = null },
        };

        var result = await this.BulkAsync("orders", rows, returning: new[] { "id", "total" });

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.Outputs["insertedCount"].Should().Be(2);
        ((IEnumerable<IReadOnlyDictionary<string, object?>>)result.Outputs["outputRows"]!).Select(r => (r["id"], r["total"])).Should().Equal((4, 1234.5678m), (5, 1m));
        (await this.SqlAsync("SELECT placed FROM orders WHERE id = 4")).Should().Be(at);
    }

    [Fact]
    public async Task Rows_that_break_a_rule_are_all_undone()
    {
        var rows = new object[] { new Dictionary<string, object?> { ["id"] = 7, ["name"] = "a" }, new Dictionary<string, object?> { ["id"] = 7, ["name"] = "b" } };

        (await this.BulkAsync("customers", rows)).Success.Should().BeFalse();

        (await this.SqlAsync("SELECT COUNT(*) FROM customers")).Should().Be(2);
    }

    [Fact]
    public async Task Imported_tables_have_keys_identities_and_types_that_linq_knows()
    {
        await this.SqlAsync("CREATE SCHEMA sales; ");
        await this.SqlAsync("CREATE TYPE dbo.Code FROM NVARCHAR(10) NOT NULL;");
        await this.SqlAsync(
            """
            CREATE TABLE sales.kinds (a UNIQUEIDENTIFIER, b INT, c BIT NOT NULL, d TINYINT, e FLOAT, f DATETIME2, g ROWVERSION, h VARBINARY(MAX), i MONEY, j XML, k dbo.Code, l TIME, m REAL,
                n SMALLDATETIME, o NCHAR(3), p IMAGE, q NTEXT, r DATETIMEOFFSET, s DATE, CONSTRAINT pk_kinds PRIMARY KEY (c, k));
            """);
        var catalog = new InMemoryWorkflowTableCatalog();

        (await new CatalogSchemaImporter(this.Factory(), catalog).ImportAsync(ConnId)).Should().Be(3);

        var tables = await catalog.ListAsync(ConnId);
        tables.Single(t => t.TableName == "orders").Should().BeEquivalentTo(new WorkflowTableMetadata(ConnId, "orders", "dbo", new WorkflowColumnMetadata[]
        {
            new("id", "int", false, true, true), new("customer_id", "int", false), new("total", "decimal", false), new("placed", "datetimeoffset", true),
        }));
        var kinds = tables.Single(t => t.TableName == "kinds");
        kinds.Schema.Should().Be("sales");
        kinds.Columns!.Where(c => c.IsPrimaryKey).Select(c => c.Name).Should().Equal("c", "k");
        kinds.Columns!.Single(c => c.Name == "k").DataType.Should().Be("nvarchar");
        kinds.Columns!.Single(c => c.Name == "g").DataType.Should().Be("rowversion", "timestamp is no time in SQL Server");
        kinds.Columns!.Where(c => !SqlTypeMapper.TryMap(c.DataType, c.Nullable, out _)).Should().BeEmpty();

        var rows = await this.LinqAsync("return db.kinds.Where(k => k.c).ToList();", new[] { kinds });
        rows.Success.Should().BeTrue(rows.ErrorMessage);
    }

    [Fact]
    public async Task Typed_linq_reads_imported_tables()
    {
        var catalog = new InMemoryWorkflowTableCatalog();
        await new CatalogSchemaImporter(this.Factory(), catalog).ImportAsync(ConnId);

        var result = await this.LinqAsync(
            "return db.orders.Where(o => o.total > 10m).OrderByDescending(o => o.total).Skip(1).Take(5).ToList();", (await catalog.ListAsync(ConnId)).ToArray());

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.Outputs["rowCount"].Should().Be(1);
    }

    private Task<object?> SqlAsync(string sql) => SqlServerDatabase.ScalarAsync(this.connection, sql);

    private Task<ModuleResult> ExecuteAsync(string command, Dictionary<string, object?>? parameters = null, bool expectsId = false)
        => this.RunAsync(new DatabaseExecuteModule(), new() { ["command"] = command, ["parameters"] = parameters ?? new(), ["expectsLastInsertId"] = expectsId });

    private Task<ModuleResult> TransactionAsync(string isolation, params string[] commands)
        => this.RunAsync(new DatabaseTransactionModule(), new()
        {
            ["isolationLevel"] = isolation,
            ["operations"] = commands.Select(sql => (object)new Dictionary<string, object?> { ["sql"] = sql }).ToArray(),
        });

    private Task<ModuleResult> BulkAsync(string table, object[] rows, int batchSize = 1000, string[]? returning = null)
        => this.RunAsync(new DatabaseBulkInsertModule(), new()
        {
            ["tableName"] = table, ["data"] = rows, ["batchSize"] = batchSize, ["returningColumns"] = returning,
        });

    private Task<ModuleResult> RunAsync(IWorkflowModule module, Dictionary<string, object?> properties)
        => module.ExecuteAsync(this.Context(properties), CancellationToken.None);

    private async Task<ModuleResult> LinqAsync(string body, WorkflowTableMetadata[] tables)
    {
        var schema = new ModuleSchema(Arr<PortDefinition>.Empty, Arr<PortDefinition>.Empty, Arr<ModulePropertyDefinition>.Empty);
        var compiled = await new WorkflowLinqCompiler(new TableTypeResolver()).CompileAsync(new LinqCompileRequest("def1", "node1", body, tables, schema));
        compiled.Success.Should().BeTrue();
        var key = this.Cache().ComputeKey("def1", "node1", body, LinqCodegen.SchemaVersion, tables);
        await this.Cache().StoreAsync(key, compiled.AssemblyBytes!);
        return await this.linq.ExecuteAsync(this.Context(new() { ["compiledAssemblyKey"] = key }), CancellationToken.None);
    }

    private ModuleExecutionContext Context(Dictionary<string, object?> properties) => new()
    {
        Inputs = new Dictionary<string, object?>(),
        Properties = new Dictionary<string, object?>(properties) { ["connectionId"] = ConnId },
        Variables = new Dictionary<string, object?>(),
        Logger = NullLogger.Instance,
        Services = new LinqServiceProvider(this.Cache(), new CollectibleScriptRunner(), this.Factory()),
        ExecutionId = Guid.NewGuid(),
        NodeId = "node",
    };

    private CompiledAssemblyCache Cache() => new(this.blobStore, this.signer, Options.Create(new LinqCompileCacheOptions()));

    private DefaultDbConnectionFactory Factory()
    {
        var options = new DatabaseConnectionsOptions();
        options.Connections[ConnId] = new DbConnectionDescriptor(ConnId, this.provider, this.connection);
        return new DefaultDbConnectionFactory(new InMemoryDbConnectionRegistry(Options.Create(options)), new DefaultDbProviderRegistry());
    }

    private sealed class LinqServiceProvider : IServiceProvider
    {
        private readonly ICompiledAssemblyCache cache;
        private readonly ILinqScriptRunner runner;
        private readonly IDbConnectionFactory factory;

        public LinqServiceProvider(ICompiledAssemblyCache cache, ILinqScriptRunner runner, IDbConnectionFactory factory)
        {
            this.cache = cache;
            this.runner = runner;
            this.factory = factory;
        }

        public object? GetService(Type serviceType)
            => serviceType == typeof(ICompiledAssemblyCache) ? this.cache
             : serviceType == typeof(ILinqScriptRunner) ? this.runner
             : serviceType == typeof(IDbConnectionFactory) ? this.factory
             : null;
    }

    private sealed class InMemoryBlobStore : IBlobStore
    {
        private readonly ConcurrentDictionary<string, byte[]> store = new(StringComparer.Ordinal);

        public async Task<string> PutAsync(string key, Stream data, string? contentType = null, CancellationToken ct = default)
        {
            using var ms = new MemoryStream();
            await data.CopyToAsync(ms, ct).ConfigureAwait(false);
            this.store[key] = ms.ToArray();
            return "etag";
        }

        public Task<Stream?> GetAsync(string key, CancellationToken ct = default)
            => Task.FromResult<Stream?>(this.store.TryGetValue(key, out var b) ? new MemoryStream(b, writable: false) : null);

        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) => Task.FromResult(this.store.TryRemove(key, out _));

        public Task<bool> ExistsAsync(string key, CancellationToken ct = default) => Task.FromResult(this.store.ContainsKey(key));

        public async IAsyncEnumerable<BlobInfo> ListAsync(
            string prefix,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var kvp in this.store)
            {
                if (kvp.Key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    yield return new BlobInfo(kvp.Key, kvp.Value.Length, DateTimeOffset.UtcNow);
                }
            }

            await Task.CompletedTask.ConfigureAwait(false);
        }

        public Task<string> GeneratePresignedUrlAsync(string key, TimeSpan expiry, CancellationToken ct = default) => Task.FromResult($"memory://{key}");
    }
}
