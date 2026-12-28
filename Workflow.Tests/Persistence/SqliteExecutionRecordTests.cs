// <copyright file="SqliteExecutionRecordTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Sqlite;
using Xunit;

/// <summary>The contract against SQLite, on a file database so concurrent connections behave like production.</summary>
public sealed class SqliteExecutionRecordTests : ExecutionRecordContract, IAsyncLifetime
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"runs-{Guid.NewGuid():N}.db");
    private SqlitePersistenceProvider? provider;

    protected override IExecutionHistoryRepository History => this.provider!.ExecutionHistory;

    public async Task InitializeAsync()
    {
        this.provider = new SqlitePersistenceProvider($"Data Source={this.path}");
        await this.provider.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await this.provider!.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(this.path);
    }

    protected override Task<Guid> WorkflowAsync() => this.provider!.Workflows.CreateAsync(Definition());
}

/// <summary>The history that other tests use must behave like the real ones.</summary>
public sealed class InMemoryExecutionRecordTests : ExecutionRecordContract
{
    protected override IExecutionHistoryRepository History { get; } = new InMemoryExecutionHistory();

    protected override bool RefusesARecordWithoutANode => false;
}
