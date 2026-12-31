// <copyright file="SqlServerContractTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using System.Data.Common;
using FluentMigrator.Runner;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.SqlServer;
using Workflow.Persistence.SqlServer.Migrations;
using Workflow.Tests.Persistence;
using Workflow.Tests.Persistence.Locks;
using Xunit;

// Every contract against SQL Server, once for each way a database can be: see SqlServerWithText and SqlServerWithJson.
public abstract class SqlServerVariableStoreTests<T>(T database) : VariableStoreContract, IClassFixture<T>
    where T : SqlServerDatabase
{
    protected override IPersistenceProvider Provider => database.Provider;
}

[Trait("Category", "Integration")]
public sealed class SqlServerVariableStoreTests(SqlServerWithText database) : SqlServerVariableStoreTests<SqlServerWithText>(database);

[Trait("Category", "Integration")]
public sealed class SqlServerJsonVariableStoreTests(SqlServerWithJson database) : SqlServerVariableStoreTests<SqlServerWithJson>(database);

public abstract class SqlServerCompletionNoticesTests<T>(T database) : CompletionNoticesContract, IClassFixture<T>
    where T : SqlServerDatabase
{
    protected override IPersistenceProvider Provider => database.Provider;

    protected override Task ExecuteSqlAsync(string sql) => database.ExecuteAsync(sql);
}

[Trait("Category", "Integration")]
public sealed class SqlServerCompletionNoticesTests(SqlServerWithText database) : SqlServerCompletionNoticesTests<SqlServerWithText>(database);

[Trait("Category", "Integration")]
public sealed class SqlServerJsonCompletionNoticesTests(SqlServerWithJson database) : SqlServerCompletionNoticesTests<SqlServerWithJson>(database);

public abstract class SqlServerRunWaitStoreTests<T>(T database) : RunWaitStoreContract, IClassFixture<T>
    where T : SqlServerDatabase
{
    protected override IPersistenceProvider Provider => database.Provider;

    [Fact]
    public async Task ARunThatWaitedBeforeTheUpgrade_CanBeListedAndAnsweredAsBefore()
    {
        var old = await database.NewDatabaseAsync();
        using (var services = new ServiceCollection()
            .AddSingleton(JsonColumnType.Text)
            .AddFluentMigratorCore()
            .ConfigureRunner(rb => rb.AddSqlServer2016().WithGlobalConnectionString(old).ScanIn(typeof(Migration_001_InitialSchema).Assembly).For.Migrations())
            .BuildServiceProvider())
        {
            services.GetRequiredService<IMigrationRunner>().MigrateUp(2);
        }

        var run = Guid.NewGuid();
        await SqlServerDatabase.ExecuteAsync(old, $"""
            INSERT INTO executions (id, workflow_id, state, started_at) VALUES ('{run}', '{Guid.NewGuid()}', 'Waiting', '2026-12-26T10:00:00Z');
            INSERT INTO execution_ownership (execution_id, workflow_id, owner, resumable, sequence, [checkpoint]) VALUES ('{run}', '{Guid.NewGuid()}', 'waiting', 0, 1, 0x09);
            INSERT INTO run_waits (execution_id, node_id, [open], since) VALUES ('{run}', 'approval', 1, '2026-12-26T10:00:00Z');
            """);

        await using var upgraded = new SqlServerPersistenceProvider(old);
        await upgraded.InitializeAsync();
        await AnOldWaitStillWorksAsync(upgraded, run);
    }

    [Fact]
    public Task ATypeCannotChange_UntilTheAnswerThatWasCheckedAgainstIt_IsStored() => this.ATypeCannotChangeUntilTheAnswerIsStoredAsync(
        async () =>
        {
            var connection = new SqlConnection(database.ConnectionString);
            await connection.OpenAsync();
            return connection;
        },
        "SELECT @@SPID",
        "SELECT node_id FROM run_waits WITH (HOLDLOCK, ROWLOCK) WHERE execution_id = @run AND node_id = N'approval'",
        "SELECT session_id FROM sys.dm_exec_requests WHERE blocking_session_id = @blocker");

    protected override async Task<long> CountAsync(string sql) => (int)(await database.ScalarAsync(sql))!;
}

[Trait("Category", "Integration")]
public sealed class SqlServerRunWaitStoreTests(SqlServerWithText database) : SqlServerRunWaitStoreTests<SqlServerWithText>(database);

[Trait("Category", "Integration")]
public sealed class SqlServerJsonRunWaitStoreTests(SqlServerWithJson database) : SqlServerRunWaitStoreTests<SqlServerWithJson>(database);

public abstract class SqlServerAuditLogTests<T>(T database) : AuditLogContract, IClassFixture<T>
    where T : SqlServerDatabase
{
    protected override IPersistenceProvider Provider => database.Provider;

    protected override Task ExecuteSqlAsync(string sql)
    {
        // The contract only renames tables: ALTER TABLE a RENAME TO b.
        var words = sql.Split(' ');
        return database.ExecuteAsync($"EXEC sp_rename '{words[2]}', '{words[5]}'");
    }
}

[Trait("Category", "Integration")]
public sealed class SqlServerAuditLogTests(SqlServerWithText database) : SqlServerAuditLogTests<SqlServerWithText>(database);

[Trait("Category", "Integration")]
public sealed class SqlServerJsonAuditLogTests(SqlServerWithJson database) : SqlServerAuditLogTests<SqlServerWithJson>(database);

public abstract class SqlServerWorkflowRevisionTests<T>(T database) : WorkflowRevisionContract, IClassFixture<T>
    where T : SqlServerDatabase
{
    protected override IPersistenceProvider Provider => database.Provider;

    protected override Task BlockNextRevisionAsync(Guid id) => database.ExecuteAsync($"""
        INSERT INTO workflow_revisions (workflow_id, revision, definition, version_label, saved_at)
        SELECT workflow_id, 2, definition, version_label, saved_at FROM workflow_revisions WHERE workflow_id = '{id}'
        """);
}

[Trait("Category", "Integration")]
public sealed class SqlServerWorkflowRevisionTests(SqlServerWithText database) : SqlServerWorkflowRevisionTests<SqlServerWithText>(database);

[Trait("Category", "Integration")]
public sealed class SqlServerJsonWorkflowRevisionTests(SqlServerWithJson database) : SqlServerWorkflowRevisionTests<SqlServerWithJson>(database);

public abstract class SqlServerExecutionOwnershipStoreTests<T>(T database) : ExecutionOwnershipStoreContract, IClassFixture<T>
    where T : SqlServerDatabase
{
    protected override IExecutionOwnershipStore Store => database.Provider.ExecutionOwnership!;
}

[Trait("Category", "Integration")]
public sealed class SqlServerExecutionOwnershipStoreTests(SqlServerWithText database) : SqlServerExecutionOwnershipStoreTests<SqlServerWithText>(database);

[Trait("Category", "Integration")]
public sealed class SqlServerJsonExecutionOwnershipStoreTests(SqlServerWithJson database) : SqlServerExecutionOwnershipStoreTests<SqlServerWithJson>(database);

public abstract class SqlServerDistributedLockTests<T>(T database) : DistributedLockContract, IClassFixture<T>
    where T : SqlServerDatabase
{
    protected override IDistributedLock Lock => database.Provider.Locks!;
}

[Trait("Category", "Integration")]
public sealed class SqlServerDistributedLockTests(SqlServerWithText database) : SqlServerDistributedLockTests<SqlServerWithText>(database);

[Trait("Category", "Integration")]
public sealed class SqlServerJsonDistributedLockTests(SqlServerWithJson database) : SqlServerDistributedLockTests<SqlServerWithJson>(database);

public abstract class SqlServerExecutionRecordTests<T>(T database) : ExecutionRecordContract, IClassFixture<T>
    where T : SqlServerDatabase
{
    protected override IExecutionHistoryRepository History => database.Provider.ExecutionHistory;

    protected override Task<Guid> WorkflowAsync() => database.Provider.Workflows.CreateAsync(Definition());
}

[Trait("Category", "Integration")]
public sealed class SqlServerExecutionRecordTests(SqlServerWithText database) : SqlServerExecutionRecordTests<SqlServerWithText>(database);

[Trait("Category", "Integration")]
public sealed class SqlServerJsonExecutionRecordTests(SqlServerWithJson database) : SqlServerExecutionRecordTests<SqlServerWithJson>(database);

public abstract class SqlServerProviderTests<T>(T database) : SqlProviderContract, IClassFixture<T>
    where T : SqlServerDatabase
{
    protected override IPersistenceProvider Provider => database.Provider;

    protected override string ProviderName => "sqlserver";

    protected override IPersistenceProvider Unreachable
        => new SqlServerPersistenceProvider("Server=127.0.0.1,19999;Database=nope;User Id=nope;Password=nope;Connect Timeout=2", SqlServerRelease.Sql2022);
}

[Trait("Category", "Integration")]
public sealed class SqlServerProviderTests(SqlServerWithText database) : SqlServerProviderTests<SqlServerWithText>(database);

[Trait("Category", "Integration")]
public sealed class SqlServerJsonProviderTests(SqlServerWithJson database) : SqlServerProviderTests<SqlServerWithJson>(database);

public abstract class SqlServerSharedRegistrationTests<T>(T database) : SharedRegistrationContract, IClassFixture<T>
    where T : SqlServerDatabase
{
    protected override string ProviderName => "sqlserver";

    protected override string ConnectionString => database.ConnectionString;

    protected override IPersistenceProvider NewProvider(string connectionString) => new SqlServerPersistenceProvider(connectionString);

    protected override DbConnection Connect(string connectionString) => new SqlConnection(connectionString);

    protected override Task<string> NewDatabaseAsync() => database.NewDatabaseAsync();
}

[Trait("Category", "Integration")]
public sealed class SqlServerSharedRegistrationTests(SqlServerWithText database) : SqlServerSharedRegistrationTests<SqlServerWithText>(database);

[Trait("Category", "Integration")]
public sealed class SqlServerJsonSharedRegistrationTests(SqlServerWithJson database) : SqlServerSharedRegistrationTests<SqlServerWithJson>(database);
