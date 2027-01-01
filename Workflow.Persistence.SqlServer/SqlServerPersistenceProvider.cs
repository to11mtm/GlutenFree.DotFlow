// <copyright file="SqlServerPersistenceProvider.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer;

using System.Diagnostics;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.DataProvider.SqlServer;
using Workflow.Modules.Database.Abstractions;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.SqlServer.Data;
using Workflow.Persistence.SqlServer.Data.Entities;
using Workflow.Persistence.SqlServer.Repositories;

/// <summary>
/// SQL Server-backed persistence provider, for one server or a cluster.
/// </summary>
/// <remarks>
/// For SQL Server 2019 and later, and Azure SQL. The database has to exist; <see cref="InitializeAsync"/> creates the tables in it.
/// The stores work with and without <c>READ_COMMITTED_SNAPSHOT</c>, see <see cref="ReadsWaitForWrites"/>.
/// </remarks>
public sealed class SqlServerPersistenceProvider : IPersistenceProvider, ISharedDatabaseRegistries
{
    private readonly WorkflowDataConnectionFactory _factory;
    private bool _initialized;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqlServerPersistenceProvider"/> class.
    /// </summary>
    /// <param name="connectionString">The connection string.</param>
    /// <param name="release">Which SQL Server it is.</param>
    public SqlServerPersistenceProvider(string connectionString, SqlServerRelease release = SqlServerRelease.Auto)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ConnectionString = connectionString;
        Release = release;
        _factory = new WorkflowDataConnectionFactory(connectionString, release);

        Workflows = new SqlServerWorkflowRepository(_factory);
        Audit = new SqlServerAuditLog(_factory);
        CompletionNotices = new SqlServerCompletionNotices(_factory);
        ExecutionHistory = new SqlServerExecutionHistoryRepository(_factory);
        Variables = new SqlServerVariableStore(_factory);
        Blobs = new SqlServerBlobStore(_factory);
        Webhooks = new SqlServerWebhookRegistrationRepository(_factory);
        Locks = new SqlServerDistributedLock(_factory);
        RunWaits = new SqlServerRunWaitStore(_factory);
        WaitTypes = new SqlServerWaitTypeStore(_factory);
        MessageSources = new SqlServerMessageSourceStore(_factory);
        MessageConnections = new SqlServerMessageConnectionStore(_factory);
        ExecutionOwnership = new SqlServerExecutionOwnershipStore(_factory);
    }

    /// <inheritdoc/>
    public string ProviderName => "sqlserver";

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

    /// <inheritdoc />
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

    /// <summary>Gets the connection string used by this provider~ .</summary>
    public string ConnectionString { get; }

    /// <summary>Gets which SQL Server was chosen.</summary>
    public SqlServerRelease Release { get; }

    /// <summary>
    /// Gets a value indicating whether the database has <c>READ_COMMITTED_SNAPSHOT</c> off, so that reading waits for whoever is writing the
    /// same rows. Everything is correct either way. Known after <see cref="InitializeAsync"/>.
    /// </summary>
    /// <remarks>
    /// The setting isn't changed here: it applies to the whole database, also to other applications in it.
    /// </remarks>
    public bool ReadsWaitForWrites { get; private set; }

    /// <inheritdoc/>
    public IDbConnectionRegistry CreateDbConnectionRegistry(IConnectionStringProtector protector)
        => new SqlServerDbConnectionRegistry(_factory, protector);

    /// <inheritdoc/>
    public IWorkflowTableCatalog CreateTableCatalog() => new SqlServerWorkflowTableCatalog(_factory);

    /// <inheritdoc/>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await SqlServerMigrationRunner.RunMigrationsAsync(ConnectionString, Release, ct).ConfigureAwait(false);
        await using var db = _factory.Create();
        ReadsWaitForWrites = !await db.GetTable<SystemDatabase>()
            .Where(d => d.Name == SqlFn.DbName())
            .Select(d => d.ReadsSnapshots)
            .FirstAsync(ct)
            .ConfigureAwait(false);
        _initialized = true;
    }

    /// <inheritdoc/>
    public async Task<HealthCheckResult> HealthCheckAsync(CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await using var db = _factory.Create();
            await db.GetTable<SystemType>().AnyAsync(ct).ConfigureAwait(false); // the server answers, and the database can be used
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
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
