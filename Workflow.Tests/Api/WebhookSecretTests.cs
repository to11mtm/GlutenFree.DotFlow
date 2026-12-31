// <copyright file="WebhookSecretTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Api;

using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Api.Webhooks;
using Xunit;

/// <summary>
/// Webhook signing secrets at rest, on SQLite: stored encrypted, masked in every response, old plain-text
/// rows still work, and a secret that can't be used refuses every request.
/// </summary>
public sealed class WebhookSecretTests : IDisposable
{
    private const string Secret = "hunter2-signing";
    private const string Mask = "\u2022\u2022\u2022\u2022\u2022\u2022";

    private readonly Host _host = new();
    private readonly HttpClient _client;
    private readonly string _id = $"hook-{Guid.NewGuid():N}";

    public WebhookSecretTests() => _client = _host.CreateClient();

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task ASecret_IsStoredEncrypted_AndMaskedInEveryResponse()
    {
        var created = await RegisterAsync(Secret);
        created.StatusCode.Should().Be(HttpStatusCode.Created);

        (await StoredSecretAsync()).Should().StartWith("dp:v1:").And.NotContain(Secret);
        (await TriggerAsync(Secret)).Should().Be(HttpStatusCode.Accepted);
        (await TriggerAsync("wrong")).Should().Be(HttpStatusCode.Unauthorized);

        var updated = await PutAsync(new { webhookId = _id, secretKey = "second-secret", signatureScheme = "hmac-sha256" });
        foreach (var response in new[] { created, updated, await _client.GetAsync($"/api/webhooks/{_id}"), await _client.GetAsync("/api/webhooks") })
        {
            var json = (await response.Content.ReadFromJsonAsync<JsonElement>()).ToString();
            var text = System.Text.RegularExpressions.Regex.Unescape(json);
            text.Should().Contain(Mask).And.NotContain(Secret).And.NotContain("second-secret").And.NotContain("dp:v1:");
        }

        (await StoredSecretAsync()).Should().StartWith("dp:v1:").And.NotContain("second-secret");
        (await TriggerAsync("second-secret")).Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task APlainTextSecretFromBefore_StillValidates_AndIsEncryptedOnTheNextWrite()
    {
        await RegisterAsync(Secret);
        await StoreSecretAsync(Secret);

        (await TriggerAsync(Secret)).Should().Be(HttpStatusCode.Accepted);
        (await StoredSecretAsync()).Should().Be(Secret, because: "reading doesn't write");

        (await PutAsync(new { webhookId = _id, enabled = true })).StatusCode.Should().Be(HttpStatusCode.OK);

        (await StoredSecretAsync()).Should().StartWith("dp:v1:").And.NotContain(Secret);
        (await TriggerAsync(Secret)).Should().Be(HttpStatusCode.Accepted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecretThatCantBeDecrypted_RefusesEveryRequest_AndIsKeptUntilItIsReplaced(bool otherKeys)
    {
        await RegisterAsync(Secret);
        var unreadable = "dp:v1:" + (otherKeys
            ? new EphemeralDataProtectionProvider().CreateProtector("DotFlow.WebhookSecrets.v1").Protect(Secret)
            : "not even base64!");
        await StoreSecretAsync(unreadable);

        foreach (var key in new[] { Secret, string.Empty, unreadable, unreadable["dp:v1:".Length..], Mask })
        {
            (await TriggerAsync(key)).Should().Be(HttpStatusCode.Unauthorized);
        }

        (await TriggerAsync(null)).Should().Be(HttpStatusCode.Unauthorized);
        (await _client.GetAsync("/api/webhooks")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _client.GetStringAsync($"/api/webhooks/{_id}")).Should().NotContain("dp:v1:");

        (await PutAsync(new { webhookId = _id, enabled = true })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await StoredSecretAsync()).Should().Be(unreadable, because: "its key may come back");
        (await TriggerAsync(Secret)).Should().Be(HttpStatusCode.Unauthorized);

        (await PutAsync(new { webhookId = _id, secretKey = "new" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await TriggerAsync("new")).Should().Be(HttpStatusCode.Accepted);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task ASignedWebhookWithoutASecret_RefusesEvenARequestSignedWithAnEmptyKey(string? stored)
    {
        await RegisterAsync(Secret);
        await StoreSecretAsync(stored);

        (await TriggerAsync(string.Empty)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task TheMask_KeepsTheStoredSecretInAnUpdate_AndIsNeverStored()
    {
        (await RegisterAsync(Mask)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await RegisterAsync("dp:v1:abc")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await RegisterAsync(Secret);

        (await PutAsync(new { webhookId = _id, secretKey = Mask, signatureScheme = "hmac-sha256" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PutAsync(new { webhookId = _id, signatureScheme = "hmac-sha256" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PutAsync(new { webhookId = _id, secretKey = "dp:v1:abc" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await TriggerAsync(Mask)).Should().Be(HttpStatusCode.Unauthorized);
        (await TriggerAsync(Secret)).Should().Be(HttpStatusCode.Accepted);
    }

    private Task<HttpResponseMessage> RegisterAsync(string secretKey)
        => _client.PostAsJsonAsync("/api/webhooks", new { webhookId = _id, workflowDefinitionId = Guid.NewGuid(), secretKey, signatureScheme = "hmac-sha256" });

    private Task<HttpResponseMessage> PutAsync(object body) => _client.PutAsJsonAsync($"/api/webhooks/{_id}", body);

    private async Task<HttpStatusCode> TriggerAsync(string? key)
    {
        const string Body = "{\"a\":1}";
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/webhooks/{_id}") { Content = new StringContent(Body) };
        if (key is not null)
        {
            request.Headers.Add("X-Signature", Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(Body))).ToLowerInvariant());
        }

        return (await _client.SendAsync(request)).StatusCode;
    }

    private async Task<string?> StoredSecretAsync()
        => await ScalarAsync("SELECT secret_key FROM webhook_registrations WHERE webhook_id = $id", null) as string;

    private Task StoreSecretAsync(string? value)
        => ScalarAsync("UPDATE webhook_registrations SET secret_key = $value WHERE webhook_id = $id", value);

    private async Task<object?> ScalarAsync(string sql, string? value)
    {
        await using var connection = new SqliteConnection(_host.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", _id);
        command.Parameters.AddWithValue("$value", (object?)value ?? DBNull.Value);
        return await command.ExecuteScalarAsync();
    }

    private sealed class Host : WebApplicationFactory<Program>
    {
        public string ConnectionString { get; } = Workflow.Tests.TestSqlite.InMemory();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Persistence:Provider", "sqlite");
            builder.UseSetting("Persistence:ConnectionString", ConnectionString);
            builder.ConfigureServices(s => s.AddSingleton<IWorkflowLauncher, SigTestLauncher>());
        }
    }
}
