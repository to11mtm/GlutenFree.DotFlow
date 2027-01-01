// <copyright file="PostgresPersistenceProvider.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres;

using System.Diagnostics;
using LinqToDB;
using Workflow.Modules.Database.Abstractions;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Postgres.Data;
using Workflow.Persistence.Postgres.Repositories;

/// <summary>
///  PostgreSQL-backed persistence provider for production use~ ✨
/// </summary>
/// <remarks>
/// CopilotNote: Requires PostgreSQL 15+. Uses Npgsql for connections and linq2db for queries.
/// Run <see cref="InitializeAsync"/> once at startup — it applies FluentMigrator migrations.
/// For tests use <c>Testcontainers.PostgreSql</c> to spin up a real Postgres instance~
/// </remarks>
public sealed class PostgresPersistenceProvider : IPersistenceProvider, ISharedDatabaseRegistries
{
    private readonly WorkflowDataConnectionFactory _factory;
    private bool _initialized;

    /// <summary>
    /// Initializes a new instance of the <see cref="PostgresPersistenceProvider"/> class~ .
    /// </summary>
    /// <param name="connectionString">The Npgsql connection string.</param>
    public PostgresPersistenceProvider(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ConnectionString = connectionString;
        _factory = new WorkflowDataConnectionFactory(connectionString);

        Workflows = new PostgresWorkflowRepository(_factory);
        Audit = new PostgresAuditLog(_factory);
        CompletionNotices = new PostgresCompletionNotices(_factory);
        ExecutionHistory = new PostgresExecutionHistoryRepository(_factory);
        Variables = new PostgresVariableStore(_factory);
        Blobs = new PostgresBlobStore(_factory);
        Webhooks = new PostgresWebhookRegistrationRepository(_factory);
        Locks = new PostgresDistributedLock(_factory);
        RunWaits = new PostgresRunWaitStore(_factory);
        WaitTypes = new PostgresWaitTypeStore(_factory);
        MessageSources = new PostgresMessageSourceStore(_factory);
        MessageConnections = new PostgresMessageConnectionStore(_factory);
        ExecutionOwnership = new PostgresExecutionOwnershipStore(_factory);
    }

    /// <inheritdoc/>
    public string ProviderName => "postgres";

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

    /// <summary>
    /// Creates the registry of named database connections stored in this database, shared by every node.
    /// </summary>
    /// <param name="protector">Encrypts the stored connection strings.</param>
    /// <returns>The registry. Its table is created by <see cref="InitializeAsync"/>.</returns>
    /// <remarks>
    /// Kept out of <see cref="IPersistenceProvider"/> so that the abstraction doesn't depend on the modules
    /// layer; the host calls it once its protector is available.
    /// </remarks>
    public IDbConnectionRegistry CreateDbConnectionRegistry(IConnectionStringProtector protector)
        => new PostgresDbConnectionRegistry(_factory, protector);

    /// <summary>
    /// Creates the catalog of table definitions (Linq Studio) stored in this database, shared by every node.
    /// </summary>
    /// <returns>The catalog. Its table is created by <see cref="InitializeAsync"/>.</returns>
    public IWorkflowTableCatalog CreateTableCatalog() => new PostgresWorkflowTableCatalog(_factory);

    /// <inheritdoc/>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await PostgresMigrationRunner.RunMigrationsAsync(ConnectionString, ct).ConfigureAwait(false);
        _initialized = true;
    }

    /// <inheritdoc/>
    public async Task<HealthCheckResult> HealthCheckAsync(CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await using var db = _factory.Create();
            await db.SelectAsync(() => PostgresFunctions.Clock(), ct).ConfigureAwait(false); // any answer will do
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

