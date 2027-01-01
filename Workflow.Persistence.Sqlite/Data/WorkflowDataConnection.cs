// <copyright file="WorkflowDataConnection.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Data;

using LinqToDB;
using LinqToDB.Data;
using Workflow.Persistence.Sqlite.Data.Entities;

/// <summary>
/// ️ Linq2Db DataConnection that exposes typed table accessors for all workflow tables~ ✨
/// </summary>
public class WorkflowDataConnection : DataConnection, IDisposable, IAsyncDisposable
{
    private Action? _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="WorkflowDataConnection"/> class~ .
    /// </summary>
    /// <param name="options">The Linq2Db data connection options.</param>
    /// <param name="disposed">Called once, when the connection is disposed.</param>
    public WorkflowDataConnection(DataOptions options, Action? disposed = null)
        : base(options)
    {
        _disposed = disposed;
    }

    /// <summary>Closes the connection, and lets the next writer go on. The base class has no method to override for that.</summary>
    public new void Dispose()
    {
        try
        {
            base.Dispose();
        }
        finally
        {
            Interlocked.Exchange(ref _disposed, null)?.Invoke();
        }
    }

    /// <summary>Like <see cref="Dispose"/>.</summary>
    /// <returns>A task.</returns>
    public new async ValueTask DisposeAsync()
    {
        try
        {
            await base.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _disposed, null)?.Invoke();
        }
    }

    /// <summary>Gets the <c>workflows</c> table~ .</summary>
    public ITable<WorkflowEntity> Workflows => this.GetTable<WorkflowEntity>();

    /// <summary>Gets the <c>workflow_revisions</c> table.</summary>
    public ITable<WorkflowRevisionEntity> WorkflowRevisions => this.GetTable<WorkflowRevisionEntity>();

    /// <summary>Gets the <c>audit_log</c> table.</summary>
    public ITable<AuditEntity> AuditLog => this.GetTable<AuditEntity>();

    /// <summary>Gets the <c>run_waits</c> table.</summary>
    public ITable<RunWaitEntity> RunWaits => this.GetTable<RunWaitEntity>();

    /// <summary>Gets the <c>wait_types</c> table.</summary>
    public ITable<WaitTypeEntity> WaitTypes => this.GetTable<WaitTypeEntity>();

    /// <summary>Gets the <c>message_sources</c> table.</summary>
    public ITable<MessageSourceEntity> MessageSources => this.GetTable<MessageSourceEntity>();

    /// <summary>Gets the connections to message brokers.</summary>
    public ITable<MessageConnectionEntity> MessageConnections => this.GetTable<MessageConnectionEntity>();

    /// <summary>Gets the <c>source_messages</c> table.</summary>
    public ITable<SourceMessageEntity> SourceMessages => this.GetTable<SourceMessageEntity>();

    /// <summary>Gets the <c>wait_type_responders</c> table.</summary>
    public ITable<WaitTypeResponderEntity> WaitTypeResponders => this.GetTable<WaitTypeResponderEntity>();

    /// <summary>Gets the <c>wait_type_ways</c> table.</summary>
    public ITable<WaitTypeWayEntity> WaitTypeWays => this.GetTable<WaitTypeWayEntity>();

    /// <summary>Gets the <c>execution_ownership</c> table.</summary>
    public ITable<ExecutionOwnerEntity> ExecutionOwners => this.GetTable<ExecutionOwnerEntity>();

    /// <summary>Gets the <c>distributed_locks</c> table.</summary>
    public ITable<DistributedLockEntity> DistributedLocks => this.GetTable<DistributedLockEntity>();

    /// <summary>Gets the <c>table_catalog</c> table.</summary>
    public ITable<TableCatalogEntity> TableCatalog => this.GetTable<TableCatalogEntity>();

    /// <summary>Gets the <c>completion_notices</c> table.</summary>
    public ITable<CompletionNoticeEntity> CompletionNotices => this.GetTable<CompletionNoticeEntity>();

    /// <summary>Gets the <c>executions</c> table~ .</summary>
    public ITable<ExecutionEntity> Executions => this.GetTable<ExecutionEntity>();

    /// <summary>Gets the <c>execution_nodes</c> table~ .</summary>
    public ITable<ExecutionNodeEntity> ExecutionNodes => this.GetTable<ExecutionNodeEntity>();

    /// <summary>Gets the <c>variables</c> table~ .</summary>
    public ITable<VariableEntity> Variables => this.GetTable<VariableEntity>();

    /// <summary>Gets the <c>blob_store</c> table~ ️.</summary>
    public ITable<BlobEntity> Blobs => this.GetTable<BlobEntity>();

    /// <summary>Gets the <c>webhook_registrations</c> table~ .</summary>
    public ITable<WebhookRegistrationEntity> WebhookRegistrations => this.GetTable<WebhookRegistrationEntity>();

    /// <summary>Gets the <c>db_connections</c> table (Phase 2.4.a.5)~ 📇.</summary>
    public ITable<DbConnectionEntity> DbConnections => this.GetTable<DbConnectionEntity>();
}

