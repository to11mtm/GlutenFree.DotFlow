// <copyright file="WorkflowTableCatalogTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Modules.Database;

using System;
using System.IO;
using System.Net.Http.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Workflow.Api.Database;
using Workflow.Modules.Database.Abstractions;
using Workflow.Modules.Database.Catalog;
using Workflow.Persistence.Sqlite;
using Xunit;

/// <summary>
/// The in-memory and SQLite table catalogs behave the same, and the SQLite one survives a restart. The
/// Postgres one is covered by <c>PostgresSharedRegistrationTests</c>.
/// </summary>
public sealed class WorkflowTableCatalogTests : IDisposable
{
    private readonly string dbPath = Path.Combine(Path.GetTempPath(), $"dotflow-catalog-{Guid.NewGuid():N}.db");

    private string ConnectionString => $"Data Source={this.dbPath};Pooling=False";

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(this.dbPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tables_round_trip_with_case_insensitive_keys(bool sqlite)
    {
        var catalog = sqlite ? await this.SqliteCatalogAsync() : new InMemoryWorkflowTableCatalog();
        var orders = new WorkflowTableMetadata(
            "Shop", "Orders", "sales", [new("id", "integer", false, true, true), new("total", "numeric", true)]);
        var plugin = new WorkflowTableMetadata("Shop", "_audit", ClrTypeName: "Plugin.Audit", AssemblyName: "Plugin");
        await catalog.UpsertAsync(orders);
        await catalog.UpsertAsync(plugin);
        await catalog.UpsertAsync(orders with { ConnectionId = "Other" });

        (await catalog.ListAsync("SHOP")).Should().BeEquivalentTo([orders, plugin], o => o.WithStrictOrdering());

        var changed = new WorkflowTableMetadata("shop", "ORDERS", null, [new("id", "bigint", false)]);
        await catalog.UpsertAsync(changed);
        (await catalog.ListAsync("Shop")).Should().BeEquivalentTo([changed, plugin], o => o.WithStrictOrdering());

        (await catalog.RemoveAsync("SHOP", "orders")).Should().BeTrue();
        (await catalog.RemoveAsync("SHOP", "orders")).Should().BeFalse();
        (await catalog.RemoveConnectionAsync("SHOP")).Should().Be(1);
        (await catalog.ListAsync("Shop")).Should().BeEmpty();
        (await catalog.ListAsync("Other")).Should().ContainSingle("another connection keeps its tables");
    }

    [Fact]
    public async Task Deleting_a_connection_deletes_its_tables()
    {
        using var host = new ApiHost(this.ConnectionString);
        using var client = host.CreateClient();
        await AddTableAsync(client, "shop");
        (await client.PostAsJsonAsync("/api/database/connections", new DbConnectionRequest("shop", "sqlite", "Data Source=x"))).EnsureSuccessStatusCode();

        (await client.DeleteAsync("/api/database/connections/shop")).EnsureSuccessStatusCode();

        (await CatalogAsync(client, "shop")).Should().BeEmpty();
    }

    [Fact]
    public async Task With_sqlite_persistence_the_catalog_survives_a_restart()
    {
        using (var host = new ApiHost(this.ConnectionString))
        using (var client = host.CreateClient())
        {
            await AddTableAsync(client, "shop");
        }

        using (var host = new ApiHost(this.ConnectionString))
        using (var client = host.CreateClient())
        {
            (await CatalogAsync(client, "shop")).Should().ContainSingle(t => t.TableName == "Orders");
        }
    }

    private static async Task AddTableAsync(HttpClient client, string connectionId)
        => (await client.PutAsJsonAsync(
            $"/api/database/catalog/{connectionId}/Orders",
            new CatalogTableUpsertRequest(null, [new("id", "integer", false)], null, null))).EnsureSuccessStatusCode();

    private static async Task<CatalogTableDto[]> CatalogAsync(HttpClient client, string connectionId)
        => (await client.GetFromJsonAsync<CatalogTableDto[]>($"/api/database/catalog/{connectionId}"))!;

    private async Task<IWorkflowTableCatalog> SqliteCatalogAsync()
    {
        var provider = new SqlitePersistenceProvider(this.ConnectionString);
        await provider.InitializeAsync();
        return provider.CreateTableCatalog();
    }

    private sealed class ApiHost(string connectionString) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Persistence:Provider", "sqlite");
            builder.UseSetting("Persistence:ConnectionString", connectionString);
        }
    }
}
