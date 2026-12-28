// <copyright file="ExecutionRecordStoreTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Npgsql;
using Testcontainers.PostgreSql;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Nats;
using Workflow.Persistence.Postgres;
using Workflow.Tests.Persistence;
using Xunit;

/// <summary>One Postgres server for all tests of the class.</summary>
public sealed class ExecutionRecordPostgres : IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder()
        .WithImage("postgres:15-alpine")
        .WithDatabase("record_test")
        .WithUsername("test")
        .WithPassword("test")
        .Build();

    public PostgresPersistenceProvider Provider { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await this.container.StartAsync();
        this.Provider = new PostgresPersistenceProvider(this.container.GetConnectionString());
        await this.Provider.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await this.Provider.DisposeAsync();
        await this.container.DisposeAsync();
    }
}

/// <summary>The contract against Postgres.</summary>
[Trait("Category", "Integration")]
public sealed class PostgresExecutionRecordTests : ExecutionRecordContract, IClassFixture<ExecutionRecordPostgres>
{
    private readonly ExecutionRecordPostgres server;

    public PostgresExecutionRecordTests(ExecutionRecordPostgres server) => this.server = server;

    protected override IExecutionHistoryRepository History => this.server.Provider.ExecutionHistory;

    protected override Task<Guid> WorkflowAsync() => this.server.Provider.Workflows.CreateAsync(Definition());

    /// <summary>Why the executor can't rely on JSON being storable (<c>WorkflowExecutor.RunRecord.cs</c>).</summary>
    [Fact]
    public async Task A_null_character_is_refused_but_the_run_can_still_end()
    {
        var id = Guid.NewGuid();
        await this.History.AcceptExecutionAsync(new ExecutionRecord(id, await this.WorkflowAsync(), ExecutionState.Pending, DateTimeOffset.UtcNow));

        var end = () => this.History.EndExecutionAsync(
            id, ExecutionState.Completed, DateTimeOffset.UtcNow, outputs: new Dictionary<string, object?> { ["a.b"] = "x\0y" });

        await end.Should().ThrowAsync<PostgresException>();
        (await this.History.EndExecutionAsync(id, ExecutionState.Completed, DateTimeOffset.UtcNow)).Should().Be(EndExecutionResult.Ended);
    }

    /// <summary>Migration 15 on a database with runs: nothing is lost on the way up, and only the end of long errors on the way down.</summary>
    [Fact]
    public async Task Errors_survive_the_upgrade_that_lifts_their_limit()
    {
        var connection = this.server.Provider.ConnectionString;
        async Task<Guid> FailAsync(string error)
        {
            var id = Guid.NewGuid();
            await this.History.AcceptExecutionAsync(new ExecutionRecord(id, await this.WorkflowAsync(), ExecutionState.Pending, DateTimeOffset.UtcNow));
            await this.History.RecordNodeExecutionAsync(new NodeExecutionRecord(id, "n", NodeExecutionState.Failed, DateTimeOffset.UtcNow, Error: error));
            (await this.History.EndExecutionAsync(id, ExecutionState.Failed, DateTimeOffset.UtcNow, error)).Should().Be(EndExecutionResult.Ended);
            return id;
        }

        async Task ErrorsAre(Guid id, string error)
        {
            (await this.History.GetExecutionAsync(id))!.Error.Should().Be(error);
            (await this.History.GetNodeExecutionsAsync(id)).Single().Error.Should().Be(error);
        }

        async Task<long> NewestMigrationAsync()
        {
            await using var source = NpgsqlDataSource.Create(connection);
            await using var command = source.CreateCommand("SELECT MAX(\"Version\") FROM \"VersionInfo\"");
            return (long)(await command.ExecuteScalarAsync())!;
        }

        var longRun = await FailAsync(new string('x', 5000));
        while (await NewestMigrationAsync() >= 15)
        {
            await PostgresMigrationRunner.RollbackLastMigrationAsync(connection);
        }

        Guid shortRun;
        try
        {
            await ErrorsAre(longRun, new string('x', 4000));
            shortRun = await FailAsync("broken");
        }
        finally
        {
            await PostgresMigrationRunner.RunMigrationsAsync(connection);
        }

        await ErrorsAre(shortRun, "broken");
        await ErrorsAre(await FailAsync(new string('y', 5000)), new string('y', 5000));
    }
}

/// <summary>The contract against NATS.</summary>
[Trait("Category", "Integration")]
public sealed class NatsExecutionRecordTests : ExecutionRecordContract, IClassFixture<NatsRevisionServer>, IAsyncLifetime
{
    private readonly NatsPersistenceProvider provider;

    public NatsExecutionRecordTests(NatsRevisionServer server) => this.provider = new NatsPersistenceProvider(server.Url);

    protected override IExecutionHistoryRepository History => this.provider.ExecutionHistory;

    public Task InitializeAsync() => this.provider.InitializeAsync();

    public async Task DisposeAsync() => await this.provider.DisposeAsync();
}
