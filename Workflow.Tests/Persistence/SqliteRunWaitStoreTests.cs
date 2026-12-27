// <copyright file="SqliteRunWaitStoreTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using System;
using System.IO;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Sqlite;
using Xunit;

/// <summary>The contract against SQLite.</summary>
public sealed class SqliteRunWaitStoreTests : RunWaitStoreContract, IAsyncLifetime
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"waits-{Guid.NewGuid():N}.db");
    private SqlitePersistenceProvider? provider;

    protected override IPersistenceProvider Provider => this.provider!;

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

    [Fact]
    public async Task TimesAreStoredAsUtcText_WhichIsComparedAsText()
    {
        var run = await this.RunAsync();

        await this.Provider.RunWaits!.SignalAsync(run, "approval", new byte[] { 1 }, new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.FromHours(2)));

        (await this.CountAsync($"SELECT COUNT(*) FROM run_waits WHERE execution_id = '{run}' AND answered_at = '2026-12-26T10:00:00.0000000+00:00'"))
            .Should().Be(1);
    }

    protected override async Task<long> CountAsync(string sql)
    {
        await using var conn = new SqliteConnection(this.provider!.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
}
