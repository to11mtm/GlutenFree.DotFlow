// <copyright file="SqliteVariableStoreTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using System;
using System.IO;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Sqlite;
using Xunit;

/// <summary>The contract against SQLite.</summary>
public sealed class SqliteVariableStoreTests : VariableStoreContract, IAsyncLifetime
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"variables-{Guid.NewGuid():N}.db");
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

    /// <summary>Such rows are from before writes at the same time were put in order.</summary>
    [Fact]
    public async Task Of_two_old_rows_with_one_version_the_later_one_counts_everywhere()
    {
        await this.Provider.Variables.SetVariableAsync(VariableScope.Global, "twice", "first");
        await using (var conn = new SqliteConnection(this.provider!.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO variables (scope_kind, scope_id, name, value, value_type, version, created_at, updated_at)
                SELECT scope_kind, scope_id, name, '"second"', value_type, version, created_at, updated_at FROM variables WHERE name = 'twice'
                """;
            (await cmd.ExecuteNonQueryAsync()).Should().Be(1);
        }

        (await this.Provider.Variables.GetVariableAsync(VariableScope.Global, "twice"))!.Value!.ToString().Should().Be("second");
        (await this.Provider.Variables.GetAllVariablesAsync(VariableScope.Global))["twice"]!.ToString().Should().Be("second");

        await this.Provider.Variables.SetVariableAsync(VariableScope.Global, "twice", "third");
        (await this.Provider.Variables.GetVariableAsync(VariableScope.Global, "twice"))!.Version.Should().Be(2);
    }
}
