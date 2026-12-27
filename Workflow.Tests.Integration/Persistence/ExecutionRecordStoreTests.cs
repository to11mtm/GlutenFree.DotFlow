// <copyright file="ExecutionRecordStoreTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using System;
using System.Threading.Tasks;
using Testcontainers.PostgreSql;
using Workflow.Persistence.Abstractions;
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
