// <copyright file="SharedRegistrationContract.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using LanguageExt;
using LanguageExt.UnsafeValueAccess;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Api.Database;
using Workflow.Api.Webhooks;
using Workflow.Core.Models;
using Workflow.Modules.Database.Abstractions;
using Workflow.Persistence.Abstractions;
using Xunit;

/// <summary>
/// Webhook registrations, named database connections and the Linq Studio table catalog are shared by every
/// node on one database. A "node" is a separate provider instance, or a separate API host.
/// </summary>
public abstract class SharedRegistrationContract
{
    private const string Secret = "Host=orders;Username=app;Password=hunter2";

    // What the theories call the provider itself, in contrast to "composite".
    private const string Direct = "direct";

    /// <summary>Gets the value of <c>Persistence:Provider</c>.</summary>
    protected abstract string ProviderName { get; }

    /// <summary>Gets the connection string of a database with all tables.</summary>
    protected abstract string ConnectionString { get; }

    [Fact]
    public async Task Webhooks_registered_updated_and_deleted_on_one_provider_are_seen_by_the_other()
    {
        var (a, b) = (Webhooks(), Webhooks());
        var id = NewId("Hook");
        var original = WebhookRegistration.Create(id, Guid.NewGuid(), ["POST", "PUT"]) with
        {
            SecretKey = Option<string>.Some("key"),
            SignatureScheme = Option<string>.Some("github"),
            CreatedAt = new DateTimeOffset(2026, 12, 19, 8, 30, 0, TimeSpan.FromHours(2)),
        };

        (await a.RegisterAsync(original)).Success.Should().BeTrue();

        (await b.GetAsync(id)).Should().Be(original);
        (await b.GetAsync(id.ToUpperInvariant())).Should().Be(original, "ids are case-insensitive");
        (await b.ListAsync()).Should().Contain(original);
        (await b.RegisterAsync(original with { WebhookId = id.ToLowerInvariant() })).ErrorCode.Should().Be("CONFLICT");

        var changed = original with
        {
            WorkflowDefinitionId = Guid.NewGuid(),
            AllowedMethods = Arr.create("GET"),
            SecretKey = Option<string>.None,
            SignatureScheme = Option<string>.None,
            Enabled = false,
        };
        (await b.UpdateAsync(changed)).Success.Should().BeTrue();
        (await a.GetAsync(id)).Should().Be(changed);

        (await a.DeleteAsync(id.ToLowerInvariant())).Should().BeTrue();
        (await b.GetAsync(id)).Should().BeNull();
        (await b.ListAsync()).Should().NotContain(r => r.WebhookId == id);
        (await b.DeleteAsync(id)).Should().BeFalse();
        (await b.UpdateAsync(changed)).ErrorCode.Should().Be("NOT_FOUND");
    }

    [Fact]
    public async Task Connections_added_updated_and_deleted_on_one_provider_are_seen_by_the_other()
    {
        var (a, b) = (Connections(), Connections());
        var id = NewId("Orders");
        var original = new DbConnectionDescriptor(id, "postgres", Secret, "Orders");

        await a.UpsertAsync(original);

        (await b.GetAsync(id)).ValueUnsafe().Should().Be(original);
        (await b.GetAsync(id.ToUpperInvariant())).ValueUnsafe().Should().Be(original, "ids are case-insensitive");
        (await b.ListAsync()).Should().Contain(original);

        var changed = new DbConnectionDescriptor(id.ToLowerInvariant(), "sqlite", "Data Source=x", null, Enabled: false);
        await b.UpsertAsync(changed);
        (await a.GetAsync(id)).ValueUnsafe().Should().Be(changed);
        (await a.ListAsync()).Where(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase))
            .Should().ContainSingle("another casing is the same connection");

        (await a.DeleteAsync(id)).Should().BeTrue();
        (await b.GetAsync(id)).IsNone.Should().BeTrue();
        (await b.DeleteAsync(id)).Should().BeFalse();
    }

    [Fact]
    public async Task Connection_strings_are_stored_encrypted_and_an_unreadable_one_is_listed_as_disabled()
    {
        var id = NewId("Sealed");
        await Connections().UpsertAsync(new DbConnectionDescriptor(id, "postgres", Secret));

        (await StoredConnectionStringAsync(id)).Should().StartWith("enc:").And.NotContain("hunter2");

        var otherKeys = Shared()
            .CreateDbConnectionRegistry(new TestProtector("other:"));
        var unreadable = (await otherKeys.ListAsync()).Single(d => d.Id == id);
        unreadable.Enabled.Should().BeFalse();
        unreadable.ConnectionString.Should().BeEmpty();
    }

    [Fact]
    public async Task Tables_catalogued_updated_and_removed_on_one_provider_are_seen_by_the_other()
    {
        var (a, b) = (Catalog(), Catalog());
        var id = NewId("Cat");
        var original = new WorkflowTableMetadata(
            id,
            "Orders",
            "sales",
            [new("id", "integer", false, true, true), new("total", "numeric", true)]);
        var plugin = new WorkflowTableMetadata(id, "_audit", ClrTypeName: "Plugin.Audit", AssemblyName: "Plugin");

        await a.UpsertAsync(original);
        await a.UpsertAsync(plugin);
        await a.UpsertAsync(original with { ConnectionId = id + "-other" });

        (await b.ListAsync(id)).Should().BeEquivalentTo([original, plugin], o => o.WithStrictOrdering());
        (await b.ListAsync(id.ToUpperInvariant())).Should().HaveCount(2, "ids are case-insensitive");

        var changed = new WorkflowTableMetadata(id.ToLowerInvariant(), "ORDERS", null, [new("id", "bigint", false)]);
        await b.UpsertAsync(changed);
        (await a.ListAsync(id)).Should().BeEquivalentTo([changed, plugin], o => o.WithStrictOrdering(), "another casing is the same table");

        (await a.RemoveAsync(id.ToUpperInvariant(), "orders")).Should().BeTrue();
        (await b.ListAsync(id)).Should().BeEquivalentTo([plugin]);
        (await b.RemoveAsync(id, "Orders")).Should().BeFalse();

        (await b.RemoveConnectionAsync(id.ToUpperInvariant())).Should().Be(1);
        (await a.ListAsync(id)).Should().BeEmpty();
        (await a.ListAsync(id + "-other")).Should().ContainSingle("another connection keeps its tables");
    }

    [Fact]
    public async Task An_id_always_finds_itself()
    {
        // .NET and databases don't agree on the lower case of this letter.
        var id = NewId("\u0130d");

        (await Webhooks().RegisterAsync(WebhookRegistration.Create(id, Guid.NewGuid()))).Success.Should().BeTrue();
        (await Webhooks().GetAsync(id)).Should().NotBeNull();
        (await Webhooks().RegisterAsync(WebhookRegistration.Create(id, Guid.NewGuid()))).ErrorCode.Should().Be("CONFLICT");
        (await Webhooks().DeleteAsync(id)).Should().BeTrue();

        await Connections().UpsertAsync(new DbConnectionDescriptor(id, "postgres", Secret));
        (await Connections().GetAsync(id)).IsSome.Should().BeTrue();
        (await Connections().DeleteAsync(id)).Should().BeTrue();

        await Catalog().UpsertAsync(new WorkflowTableMetadata(id, id));
        (await Catalog().ListAsync(id)).Should().ContainSingle();
        (await Catalog().RemoveAsync(id, id)).Should().BeTrue();
    }

    [Fact]
    public async Task Updating_a_webhook_in_another_casing_stores_that_casing()
    {
        var id = NewId("Casing");
        await Webhooks().RegisterAsync(WebhookRegistration.Create(id, Guid.NewGuid()));

        (await Webhooks().UpdateAsync(WebhookRegistration.Create(id.ToUpperInvariant(), Guid.NewGuid()))).Success.Should().BeTrue();

        (await Webhooks().GetAsync(id))!.WebhookId.Should().Be(id.ToUpperInvariant());
    }

    [Fact]
    public async Task Nodes_that_write_the_same_id_at_once_leave_one_row_and_no_error()
    {
        var id = NewId("Race");
        var workflow = Guid.NewGuid();

        var registered = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() =>
            Webhooks().RegisterAsync(WebhookRegistration.Create(i % 2 == 0 ? id : id.ToUpperInvariant(), workflow)))));
        registered.Count(r => r.Success).Should().Be(1);

        await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() =>
            Connections().UpsertAsync(new DbConnectionDescriptor(i % 2 == 0 ? id : id.ToUpperInvariant(), "postgres", Secret)))));
        (await Connections().ListAsync()).Count(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase)).Should().Be(1);

        await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() =>
            Catalog().UpsertAsync(new WorkflowTableMetadata(i % 2 == 0 ? id : id.ToUpperInvariant(), i % 3 == 0 ? "Orders" : "ORDERS")))));
        (await Catalog().ListAsync(id)).Should().ContainSingle();
    }

    [Fact]
    public async Task Two_api_hosts_share_webhooks()
    {
        using var hostA = Host();
        using var hostB = Host();
        using var a = hostA.CreateClient();
        using var b = hostB.CreateClient();
        var id = NewId("api-hook");

        // An unsigned call to a signed webhook is refused (401) where the webhook is known, else it is 404.
        (await b.PostAsync($"/webhooks/{id}", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await a.PostAsJsonAsync("/api/webhooks", new
        {
            webhookId = id, workflowDefinitionId = Guid.NewGuid(), secretKey = "key", signatureScheme = "github",
        })).StatusCode.Should().Be(HttpStatusCode.Created);
        (await b.PostAsync($"/webhooks/{id}", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        (await a.PutAsJsonAsync($"/api/webhooks/{id}", new { webhookId = id, enabled = false })).EnsureSuccessStatusCode();
        (await b.PostAsync($"/webhooks/{id}", null)).StatusCode.Should().Be(HttpStatusCode.NotFound, "it was disabled on the other node");

        (await b.DeleteAsync($"/api/webhooks/{id}")).EnsureSuccessStatusCode();
        (await a.GetAsync($"/api/webhooks/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(Direct)]
    [InlineData("composite")]
    public async Task Webhook_secrets_are_stored_encrypted_and_every_node_can_validate_with_them(string provider)
    {
        using var hostA = Host(provider);
        using var hostB = Host(provider);
        using var a = WithoutRuns(hostA).CreateClient();
        using var b = WithoutRuns(hostB).CreateClient();
        var id = NewId("secret-hook");

        (await a.PostAsJsonAsync("/api/webhooks", new
        {
            webhookId = id, workflowDefinitionId = Guid.NewGuid(), secretKey = "hunter2", signatureScheme = "hmac-sha256",
        })).StatusCode.Should().Be(HttpStatusCode.Created);

        (await StoredWebhookSecretAsync(id)).Should().StartWith("dp:v1:").And.NotContain("hunter2");
        (await TriggerAsync(b, id, "hunter2")).Should().Be(HttpStatusCode.Accepted, "both nodes use the same keys");
        (await b.GetStringAsync($"/api/webhooks/{id}")).Should().NotContain("hunter2").And.NotContain("dp:v1:");
        (await b.GetStringAsync("/api/webhooks")).Should().NotContain("hunter2").And.NotContain("dp:v1:");

        // A row from before secrets were encrypted.
        var stored = (await Webhooks().GetAsync(id))!;
        await Webhooks().UpdateAsync(stored with { SecretKey = Option<string>.Some("old-plain") });
        (await StoredWebhookSecretAsync(id)).Should().Be("old-plain");
        (await TriggerAsync(b, id, "old-plain")).Should().Be(HttpStatusCode.Accepted);
        (await a.PutAsJsonAsync($"/api/webhooks/{id}", new { webhookId = id, enabled = true })).EnsureSuccessStatusCode();
        (await StoredWebhookSecretAsync(id)).Should().StartWith("dp:v1:").And.NotContain("old-plain");
        (await TriggerAsync(b, id, "old-plain")).Should().Be(HttpStatusCode.Accepted);

        await Webhooks().UpdateAsync(stored with { SecretKey = Option<string>.Some("dp:v1:unreadable") });
        foreach (var key in new[] { "old-plain", string.Empty, "dp:v1:unreadable" })
        {
            (await TriggerAsync(b, id, key)).Should().Be(HttpStatusCode.Unauthorized);
        }
    }

    [Theory]
    [InlineData(Direct)]
    [InlineData("composite")]
    public async Task Two_api_hosts_share_connections_even_when_the_per_node_file_store_is_enabled(string provider)
    {
        using var folder = new TempFolder();
        (string, string)[] Settings(string node) =>
        [
            ("Workflow:Database:ConnectionStore:Enabled", "true"),
            ("Workflow:Database:ConnectionStore:Path", Path.Combine(folder.Path, node + ".db")),
        ];

        using var hostA = Host(provider, Settings("a"));
        using var hostB = Host(provider, Settings("b"));
        using var a = hostA.CreateClient();
        using var b = hostB.CreateClient();
        var id = NewId("api-db");

        (await a.PostAsJsonAsync("/api/database/connections", new DbConnectionRequest(id, "postgres", Secret))).EnsureSuccessStatusCode();
        (await GetConnectionAsync(b, id))!.ConnectionString.Should().Be(Secret, "both nodes use the same keys");
        (await StoredConnectionStringAsync(id)).Should().NotContain("hunter2").And.NotContain("orders");

        (await b.PostAsJsonAsync("/api/database/connections", new DbConnectionRequest(id, "sqlite", "Data Source=x"))).EnsureSuccessStatusCode();
        (await GetConnectionAsync(a, id))!.ConnectionString.Should().Be("Data Source=x");

        (await a.DeleteAsync($"/api/database/connections/{id}")).EnsureSuccessStatusCode();
        (await GetConnectionAsync(b, id)).Should().BeNull();
        Directory.GetFiles(folder.Path).Should().BeEmpty("the shared database wins over the per-node file");
    }

    [Theory]
    [InlineData(Direct)]
    [InlineData("composite")]
    public async Task Two_api_hosts_share_the_table_catalog_until_the_connection_is_deleted(string provider)
    {
        using var folder = new TempFolder();
        var source = $"Data Source={Path.Combine(folder.Path, "shop.db")};Pooling=False";
        await using (var conn = new SqliteConnection(source))
        {
            await conn.OpenAsync();
            await using var cmd = new SqliteCommand(
                "CREATE TABLE Orders (id INTEGER PRIMARY KEY, total NUMERIC NOT NULL); CREATE TABLE Users (id INTEGER PRIMARY KEY);", conn);
            await cmd.ExecuteNonQueryAsync();
        }

        using var hostA = Host(provider);
        using var hostB = Host(provider);
        using var a = hostA.CreateClient();
        using var b = hostB.CreateClient();
        b.DefaultRequestHeaders.Add("X-Trusted-Author", "true");
        var id = NewId("api-cat");
        var connection = new DbConnectionRequest(id, "sqlite", source);

        // Imported on A: B lists the tables, and validates, previews and compiles against them.
        (await a.PostAsJsonAsync("/api/database/connections", connection)).EnsureSuccessStatusCode();
        (await a.PostAsync($"/api/database/catalog/{id}/import", null)).EnsureSuccessStatusCode();
        (await CatalogAsync(b, id)).Select(t => t.TableName).Should().Equal("Orders", "Users");
        var query = new
        {
            definitionId = "def", nodeId = "node", connectionId = id, tableNames = new[] { "Orders" },
            userCode = "return db.Orders.Where(o => o.total > 0).ToList();",
        };
        (await PostAsync<ValidateResponse>(b, "validate", query)).Success.Should().BeTrue();
        (await PostAsync<PreviewResponse>(b, "preview", query)).Success.Should().BeTrue();
        (await PostAsync<CompileResponse>(b, "compile", query)).CompiledAssemblyKey.Should().NotBeEmpty();

        // Edited on B, removed on A.
        (await b.PutAsJsonAsync(
            $"/api/database/catalog/{id}/Orders",
            new CatalogTableUpsertRequest(null, [new("id", "integer", false), new("note", "text", true)], null, null))).EnsureSuccessStatusCode();
        (await CatalogAsync(a, id)).Single(t => t.TableName == "Orders").Columns!.Select(c => c.Name).Should().Equal("id", "note");
        (await a.DeleteAsync($"/api/database/catalog/{id}/Users")).EnsureSuccessStatusCode();
        (await CatalogAsync(b, id)).Select(t => t.TableName).Should().Equal("Orders");

        // The connection is deleted on B: a new one with the same id doesn't inherit its tables.
        (await b.DeleteAsync($"/api/database/connections/{id}")).EnsureSuccessStatusCode();
        (await a.PostAsJsonAsync("/api/database/connections", connection)).EnsureSuccessStatusCode();
        (await CatalogAsync(a, id)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_connection_string_changed_in_the_configuration_replaces_the_stored_one_at_the_next_start()
    {
        var id = NewId("Configured");
        (string, string)[] Settings(string connectionString) =>
        [
            ($"Workflow:Database:Connections:{id}:Id", id),
            ($"Workflow:Database:Connections:{id}:ProviderKey", "postgres"),
            ($"Workflow:Database:Connections:{id}:ConnectionString", connectionString),
        ];

        using (var host = Host(Direct, Settings("Host=old")))
        using (var client = host.CreateClient())
        {
            (await GetConnectionAsync(client, id))!.ConnectionString.Should().Be("Host=old");
        }

        using (var host = Host(Direct, Settings("Host=new")))
        using (var client = host.CreateClient())
        {
            (await GetConnectionAsync(client, id))!.ConnectionString.Should().Be("Host=new");
        }
    }

    [Fact]
    public async Task Nodes_that_start_together_before_there_are_keys_can_read_each_others_connections()
    {
        // The first start creates the encryption keys. Migrated beforehand, or the migration lock would space
        // the nodes out and hide a race between them.
        var empty = await NewDatabaseAsync();
        await NewProvider(empty).InitializeAsync();
        var hosts = Enumerable.Range(0, 4).Select(_ => new ApiHost(
        [
            ("Persistence:Provider", ProviderName),
            ("Persistence:ConnectionString", empty),
            ("Workflow:Database:Connections:Shared:Id", "Shared"),
            ("Workflow:Database:Connections:Shared:ProviderKey", "postgres"),
            ("Workflow:Database:Connections:Shared:ConnectionString", Secret),
        ])).ToList();

        try
        {
            var clients = await Task.WhenAll(hosts.Select(h => Task.Run(() => h.CreateClient())));
            for (var i = 0; i < clients.Length; i++)
            {
                (await clients[i].PostAsJsonAsync("/api/database/connections", new DbConnectionRequest($"node{i}", "postgres", Secret)))
                    .EnsureSuccessStatusCode();
            }

            foreach (var client in clients)
            {
                foreach (var id in new[] { "Shared", "node0", "node1", "node2", "node3" })
                {
                    (await GetConnectionAsync(client, id))!.ConnectionString.Should().Be(Secret, "every node must hold the same keys ({0})", id);
                }
            }
        }
        finally
        {
            hosts.ForEach(h => h.Dispose());
        }
    }

    /// <summary>Makes another provider, like another server has.</summary>
    /// <param name="connectionString">The connection string.</param>
    /// <returns>The provider.</returns>
    protected abstract IPersistenceProvider NewProvider(string connectionString);

    /// <summary>Makes a database without tables.</summary>
    /// <returns>Its connection string.</returns>
    protected abstract Task<string> NewDatabaseAsync();

    /// <summary>Connects to a database.</summary>
    /// <param name="connectionString">The connection string.</param>
    /// <returns>The connection.</returns>
    protected abstract DbConnection Connect(string connectionString);

    private static string NewId(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    private static async Task<DbConnectionResponse?> GetConnectionAsync(HttpClient client, string id)
    {
        var response = await client.GetAsync($"/api/database/connections/{id}?reveal=true");
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DbConnectionResponse>();
    }

    private static async Task<CatalogTableDto[]> CatalogAsync(HttpClient client, string id)
        => (await client.GetFromJsonAsync<CatalogTableDto[]>($"/api/database/catalog/{id}"))!;

    private static async Task<T> PostAsync<T>(HttpClient client, string action, object query)
    {
        var response = await client.PostAsJsonAsync($"/api/database/linq/{action}", query);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private ISharedDatabaseRegistries Shared() => (ISharedDatabaseRegistries)NewProvider(ConnectionString);

    private IWorkflowTableCatalog Catalog() => Shared().CreateTableCatalog();

    private IWebhookRegistrationRepository Webhooks() => NewProvider(ConnectionString).Webhooks!;

    private IDbConnectionRegistry Connections()
        => Shared().CreateDbConnectionRegistry(new TestProtector("enc:"));

    private static WebApplicationFactory<Program> WithoutRuns(ApiHost host)
        => host.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<IWorkflowLauncher, NoRuns>()));

    private static async Task<HttpStatusCode> TriggerAsync(HttpClient client, string id, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/webhooks/{id}") { Content = new StringContent("{}") };
        request.Headers.Add("X-Signature", Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), "{}"u8)).ToLowerInvariant());
        return (await client.SendAsync(request)).StatusCode;
    }

    private Task<string> StoredWebhookSecretAsync(string id)
        => StoredAsync("SELECT secret_key FROM webhook_registrations WHERE webhook_id = @id", id);

    private Task<string> StoredConnectionStringAsync(string id)
        => StoredAsync("SELECT connection_string_encrypted FROM db_connections WHERE connection_id = @id", id);

    private async Task<string> StoredAsync(string sql, string id)
    {
        await using var conn = Connect(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = "id";
        parameter.Value = id;
        cmd.Parameters.Add(parameter);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    private ApiHost Host(string provider = Direct, params (string Key, string Value)[] settings)
    {
        IEnumerable<(string, string)> composite = new[] { "Workflows", "ExecutionHistory", "Variables", "Blobs" }.SelectMany(part => new[]
        {
            ($"Persistence:Composite:{part}:Provider", ProviderName),
            ($"Persistence:Composite:{part}:ConnectionString", ConnectionString),
        });
        return new ApiHost(
        [
            ("Persistence:Provider", provider == Direct ? ProviderName : provider),
            ("Persistence:ConnectionString", ConnectionString),
            .. composite,
            .. settings,
        ]);
    }

    private sealed class ApiHost((string Key, string Value)[] settings) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // UseSetting: Program.cs reads the persistence settings while it registers services.
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }
        }
    }

    private sealed class NoRuns : IWorkflowLauncher
    {
        public Task<Guid> LaunchAsync(WebhookRegistration registration, IReadOnlyDictionary<string, object?> inputs, CancellationToken ct = default)
            => Task.FromResult(Guid.NewGuid());
    }

    /// <summary>Reversible stand-in for Data Protection; refuses text written with another prefix.</summary>
    private sealed class TestProtector(string prefix) : IConnectionStringProtector
    {
        public string Protect(string plaintext) => prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext));

        public string Unprotect(string protectedValue)
            => protectedValue.StartsWith(prefix, StringComparison.Ordinal)
                ? Encoding.UTF8.GetString(Convert.FromBase64String(protectedValue[prefix.Length..]))
                : throw new System.Security.Cryptography.CryptographicException("Unknown key.");
    }

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("dotflow-tests-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
