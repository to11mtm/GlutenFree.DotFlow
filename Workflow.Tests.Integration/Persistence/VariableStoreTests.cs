// <copyright file="VariableStoreTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Nats;
using Workflow.Tests.Persistence;
using Xunit;

/// <summary>The contract against Postgres.</summary>
[Trait("Category", "Integration")]
public sealed class PostgresVariableStoreTests : VariableStoreContract, IClassFixture<ExecutionRecordPostgres>
{
    private readonly ExecutionRecordPostgres server;

    public PostgresVariableStoreTests(ExecutionRecordPostgres server) => this.server = server;

    protected override IPersistenceProvider Provider => this.server.Provider;
}

/// <summary>The contract against NATS.</summary>
[Trait("Category", "Integration")]
public sealed class NatsVariableStoreTests : VariableStoreContract, IClassFixture<NatsRevisionServer>, IAsyncLifetime
{
    private readonly NatsPersistenceProvider provider;

    public NatsVariableStoreTests(NatsRevisionServer server) => this.provider = new NatsPersistenceProvider(server.Url);

    protected override IPersistenceProvider Provider => this.provider;

    /// <summary>In NATS a purge leaves runs and variables, as it always has.</summary>
    protected override bool PurgesVariables => false;

    public Task InitializeAsync() => this.provider.InitializeAsync();

    public async Task DisposeAsync() => await this.provider.DisposeAsync();
}
