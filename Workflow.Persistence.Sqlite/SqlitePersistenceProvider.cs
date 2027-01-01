// <copyright file="SqlitePersistenceProvider.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite;

using System.Diagnostics;
using LinqToDB;
using Microsoft.Data.Sqlite;
using Workflow.Modules.Database.Abstractions;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Sqlite.Data;
using Workflow.Persistence.Sqlite.Repositories;

/// <summary>
///  SQLite-backed persistence provider for local dev and testing~ ✨
/// </summary>
/// <remarks>
/// CopilotNote: For in-memory test databases use the <c>AddSqlitePersistenceInMemory()</c> DI helper.
/// For file-based dev use <c>AddSqlitePersistence(connectionString)</c>.
/// Blobs are supported via <see cref="SqliteBlobStore"/> stored in the <c>blob_store</c> table~ ️
/// </remarks>
public sealed class SqlitePersistenceProvider : IPersistenceProvider
{
    private readonly WorkflowDataConnectionFactory _factory;

    // CopilotNote: For SQLite in-memory databases (Cache=Shared;Mode=Memory), the database
    // is tied to the lifetime of open connections sharing the same name. We keep one connection
    // alive for the full provider lifetime so the database doesn't vanish between calls~
    private SqliteConnection? _keepAliveConnection;

    private readonly bool _writeAheadLog;
    private bool _initialized;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqlitePersistenceProvider"/> class~ .
    /// </summary>
    /// <param name="connectionString">The SQLite connection string.</param>
    /// <param name="writeAheadLog">
    /// Whether a database file gets a write-ahead log (see <see cref="Data.WriteAheadLog"/>). Without it, SQLite is many times slower.
    /// </param>
    public SqlitePersistenceProvider(string connectionString, bool writeAheadLog = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        WorkflowDataConnectionFactory.EnsureProviderRegistered();
        _factory = new WorkflowDataConnectionFactory(connectionString);
        ConnectionString = connectionString;
        _writeAheadLog = writeAheadLog;

        Workflows = new SqliteWorkflowRepository(_factory);
        Audit = new SqliteAuditLog(_factory);
        CompletionNotices = new SqliteCompletionNotices(_factory);
        ExecutionHistory = new SqliteExecutionHistoryRepository(_factory);
        Variables = new SqliteVariableStore(_factory);
        Blobs = new SqliteBlobStore(_factory);
        Webhooks = new SqliteWebhookRegistrationRepository(_factory);
        Locks = new SqliteDistributedLock(_factory);
        RunWaits = new SqliteRunWaitStore(_factory);
        WaitTypes = new SqliteWaitTypeStore(_factory);
        MessageSources = new SqliteMessageSourceStore(_factory);
        MessageConnections = new SqliteMessageConnectionStore(_factory);
        ExecutionOwnership = new SqliteExecutionOwnershipStore(_factory);
    }

    /// <inheritdoc/>
    public string ProviderName => "sqlite";

    /// <inheritdoc/>
    public bool IsInitialized => _initialized;

    /// <inheritdoc/>
    public IWorkflowRepository Workflows { get; }

    /// <inheritdoc/>
    public IExecutionHistoryRepository ExecutionHistory { get; }

    /// <inheritdoc/>
    public IVariableStore Variables { get; }

    /// <inheritdoc/>
    public IBlobStore? Blobs { get; }

    /// <inheritdoc/>
    /// <remarks>Phase 2.3.9 — backed by <see cref="SqliteWebhookRegistrationRepository"/>~ ✨.</remarks>
    public IWebhookRegistrationRepository? Webhooks { get; }

    /// <inheritdoc/>
    public IDistributedLock? Locks { get; }

    /// <inheritdoc/>
    public IAuditLog? Audit { get; }

    /// <inheritdoc/>
    public ICompletionNotices? CompletionNotices { get; }

    /// <inheritdoc/>
    public IRunWaitStore? RunWaits { get; }

    /// <inheritdoc/>
    public IWaitTypeStore? WaitTypes { get; }

    /// <inheritdoc/>
    public IMessageSourceStore? MessageSources { get; }

    /// <inheritdoc/>
    public IMessageConnectionStore? MessageConnections { get; }

    /// <inheritdoc />
    public IExecutionOwnershipStore? ExecutionOwnership { get; }

    /// <summary>Gets why the write-ahead log isn't as asked for; <c>null</c> if it is. Known after <see cref="InitializeAsync"/>.</summary>
    public string? WriteAheadLogProblem { get; private set; }

    /// <summary>Gets the connection string used by this provider~ .</summary>
    public string ConnectionString { get; }

    /// <summary>
    /// Creates a SQLite-backed <see cref="IDbConnectionRegistry"/> sharing this provider's
    /// database (Phase 2.4.a.5)~ 📇.
    /// </summary>
    /// <param name="protector">Connection-string protector for at-rest encryption.</param>
    /// <returns>A persisted connection registry over the same SQLite database.</returns>
    /// <remarks>
    /// CopilotNote: Exposed as a factory method (rather than an <see cref="IPersistenceProvider"/>
    /// member) to keep the persistence abstraction free of a Workflow.Modules.Database dependency.
    /// The <c>db_connections</c> table is created by Migration_006 during <see cref="InitializeAsync"/>~ 🌸.
    /// </remarks>
    public IDbConnectionRegistry CreateDbConnectionRegistry(IConnectionStringProtector protector)
        => new SqliteDbConnectionRegistry(_factory, protector);

    /// <summary>Creates the catalog of table definitions (Linq Studio) stored in this database.</summary>
    /// <returns>The catalog. Its table is created by <see cref="InitializeAsync"/>.</returns>
    public IWorkflowTableCatalog CreateTableCatalog() => new SqliteWorkflowTableCatalog(_factory);

    /// <inheritdoc/>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        // Open a keep-alive connection for in-memory DBs before running migrations~
        if (ConnectionString.Contains(":memory:", StringComparison.OrdinalIgnoreCase)
            || ConnectionString.Contains("Mode=Memory", StringComparison.OrdinalIgnoreCase))
        {
            _keepAliveConnection = new SqliteConnection(ConnectionString);
            await _keepAliveConnection.OpenAsync(ct).ConfigureAwait(false);
        }

        await SqliteMigrationRunner.RunMigrationsAsync(ConnectionString, ct).ConfigureAwait(false);

        // Connections that the migrations left open would stand in the way.
        ClearPool();
        WriteAheadLogProblem = await WriteAheadLog.SetAsync(_factory, _writeAheadLog, ct).ConfigureAwait(false);
        _initialized = true;
    }

    /// <inheritdoc/>
    public async Task<HealthCheckResult> HealthCheckAsync(CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await using var db = _factory.Create();
            await db.SelectAsync(() => SqliteFunctions.UnixMilliseconds(), ct).ConfigureAwait(false); // any answer will do
            sw.Stop();

            return new HealthCheckResult(true, ProviderName, sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new HealthCheckResult(false, ProviderName, sw.Elapsed, ex.Message);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Closes the idle connections. When the last one of all processes is closed, SQLite moves the write-ahead log into the database file and
    /// removes it. Then the file is all there is to copy.
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        ClearPool();
        if (_keepAliveConnection is not null)
        {
            await _keepAliveConnection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void ClearPool()
    {
        using var connection = new SqliteConnection(ConnectionString);
        SqliteConnection.ClearPool(connection);
    }
}


