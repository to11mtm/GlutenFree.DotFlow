// <copyright file="PostgresProviderTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Postgres;
using Xunit;

/// <summary>The contract against Postgres.</summary>
[Trait("Category", "Integration")]
public sealed class PostgresProviderTests : SqlProviderContract, IClassFixture<ExecutionRecordPostgres>
{
    private readonly ExecutionRecordPostgres server;

    public PostgresProviderTests(ExecutionRecordPostgres server) => this.server = server;

    protected override IPersistenceProvider Provider => this.server.Provider;

    protected override string ProviderName => "postgres";

    protected override IPersistenceProvider Unreachable
        => new PostgresPersistenceProvider("Host=localhost;Port=19999;Database=nope;Username=nope;Password=nope;Timeout=2");
}
