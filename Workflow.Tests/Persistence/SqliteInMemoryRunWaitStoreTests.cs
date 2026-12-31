// <copyright file="SqliteInMemoryRunWaitStoreTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Sqlite;
using Xunit;

/// <summary>The contract against SQLite in shared memory, whose locks work differently from those of a file.</summary>
public sealed class SqliteInMemoryRunWaitStoreTests : RunWaitStoreContract, IAsyncLifetime
{
    private SqlitePersistenceProvider? provider;

    protected override IPersistenceProvider Provider => this.provider!;

    public async Task InitializeAsync()
    {
        this.provider = new SqlitePersistenceProvider(TestSqlite.InMemory());
        await this.provider.InitializeAsync();
    }

    public async Task DisposeAsync() => await this.provider!.DisposeAsync();

    protected override async Task<long> CountAsync(string sql)
    {
        await using var conn = new SqliteConnection(this.provider!.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
}
