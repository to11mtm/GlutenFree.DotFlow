// <copyright file="CompletionNoticeApiTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Api.V1;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Workflow.Api.Auth;
using Workflow.Api.Execution;
using Workflow.Api.V1;
using Xunit;

/// <summary>Plan 13, G6, end to end: the real server and engine, and a receiver that is a real HTTP server.</summary>
public sealed class CompletionNoticeApiTests : IAsyncLifetime
{
    private const string Secret = "a-secret-for-the-tests";
    private const string AdminKey = "notice-admin-key";
    private const string DeveloperKey = "notice-developer-key";

    private readonly ConcurrentQueue<(string Path, IHeaderDictionary Headers, string Body)> received = new();
    private WebApplication receiver = null!;
    private Factory server = null!;
    private HttpClient client = null!;
    private Func<HttpResponse, int> answer = _ => StatusCodes.Status204NoContent;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        this.receiver = builder.Build();
        this.receiver.Run(async context =>
        {
            using var reader = new StreamReader(context.Request.Body);
            this.received.Enqueue((context.Request.Path, new HeaderDictionary(context.Request.Headers.ToDictionary(h => h.Key, h => h.Value)), await reader.ReadToEndAsync()));
            context.Response.StatusCode = this.answer(context.Response);
        });
        await this.receiver.StartAsync();
        this.server = new Factory(this.receiver.Urls.Single());
        this.client = this.server.CreateClient();
        this.client.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeader, AdminKey);
    }

    public async Task DisposeAsync()
    {
        await this.server.DisposeAsync();
        await this.receiver.DisposeAsync();
    }

    [Fact]
    public async Task ARunsEnd_IsToldToTheEndpoint_ThatTheRequestNamed()
    {
        // First it sends the server somewhere else, which must not be followed.
        this.answer = response =>
        {
            response.Headers.Location = "/elsewhere";
            return this.received.Count == 1 ? StatusCodes.Status307TemporaryRedirect : StatusCodes.Status200OK;
        };

        var run = await this.StartAsync(new { callback = "PROCESS", correlationId = "order 4711" }, HttpStatusCode.OK);
        await this.EventuallyAsync(async () => await this.CountAsync("Delivered") == 1);

        this.received.Should().HaveCount(2).And.OnlyContain(r => r.Path == "/done");
        var (_, headers, body) = this.received.Last();
        var notice = JsonDocument.Parse(body).RootElement;
        notice.GetProperty("executionId").GetGuid().Should().Be(run);
        (notice.GetProperty("state").GetString(), notice.GetProperty("correlationId").GetString()).Should().Be(("Completed", "order 4711"));
        headers[CompletionNoticeSender.SignatureHeader].ToString().Should().Be(
            CompletionNoticeSender.Sign(Secret, headers[CompletionNoticeSender.TimestampHeader].ToString(), body));
        headers[CompletionNoticeSender.NoticeIdHeader].ToString().Should().Be(notice.GetProperty("noticeId").GetString());
        (await this.GetAsync($"/api/v1/executions/{run}/detail")).GetProperty("callback").GetString().Should().Be("process");
    }

    [Fact]
    public async Task AnAdministrator_SeesWhatWaits_AndCanSendItNow()
    {
        this.answer = _ => StatusCodes.Status500InternalServerError;
        await this.StartAsync(new { callback = "process" }, HttpStatusCode.OK);
        await this.EventuallyAsync(async () => await this.LastErrorAsync() == "HTTP 500");
        (await this.GetAsync("/api/v1/status")).GetProperty("completionNotices").GetProperty("waiting").GetInt32().Should().Be(1);
        var notice = (await this.GetAsync("/api/v1/completion-notices?state=waiting")).GetProperty("items")[0];
        notice.TryGetProperty("payload", out _).Should().BeFalse();
        var retry = $"/api/v1/completion-notices/{notice.GetProperty("id").GetGuid()}/retry";

        this.answer = _ => StatusCodes.Status200OK;
        (await this.client.PostAsync(retry, null)).StatusCode.Should().Be(HttpStatusCode.Accepted);

        await this.EventuallyAsync(async () => await this.CountAsync("delivered") == 1);
        (await this.client.PostAsync(retry, null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await this.client.PostAsync($"/api/v1/completion-notices/{Guid.NewGuid()}/retry", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await this.client.GetAsync("/api/v1/completion-notices?state=1")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("")]
    [InlineData("http://127.0.0.1/evil")]
    public async Task ACallerCanOnlyNameAnEndpoint(string callback)
    {
        await this.StartAsync(new { callback }, HttpStatusCode.BadRequest);

        this.received.Should().BeEmpty();
    }

    [Fact]
    public async Task TheCallback_IsPartOfTheRequestThatAnIdempotencyKeyStandsFor()
    {
        this.client.DefaultRequestHeaders.Add(ExecutionEndpoints.IdempotencyKeyHeader, "key");
        var created = await this.client.PostAsync("/api/v1/workflows", ExecutionEndpointsTests.PassthroughWorkflowJson("notice-" + Guid.NewGuid().ToString("N")));
        var path = $"/api/v1/workflows/{(await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid()}/execute";

        (await this.client.PostAsJsonAsync(path, new { })).StatusCode.Should().Be(HttpStatusCode.Accepted);

        (await this.client.PostAsJsonAsync(path, new { callback = "process" })).StatusCode.Should().Be(
            HttpStatusCode.UnprocessableEntity, "the caller would wait for a notice that never comes");
    }

    [Fact]
    public async Task NoticesAreForAdministratorsOnly()
    {
        using var developer = this.server.CreateClient();
        developer.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeader, DeveloperKey);

        (await developer.GetAsync("/api/v1/completion-notices")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await developer.PostAsync($"/api/v1/completion-notices/{Guid.NewGuid()}/retry", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private async Task<Guid> StartAsync(object body, HttpStatusCode expected)
    {
        var created = await this.client.PostAsync("/api/v1/workflows", ExecutionEndpointsTests.PassthroughWorkflowJson("notice-" + Guid.NewGuid().ToString("N")));
        var workflow = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var response = await this.client.PostAsJsonAsync($"/api/v1/workflows/{workflow}/execute/sync", body);
        response.StatusCode.Should().Be(expected);
        return expected == HttpStatusCode.OK ? (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("executionId").GetGuid() : Guid.Empty;
    }

    private Task<JsonElement> GetAsync(string path) => this.client.GetFromJsonAsync<JsonElement>(path);

    private async Task<int> CountAsync(string state) => (await this.GetAsync($"/api/v1/completion-notices?state={state}")).GetProperty("totalCount").GetInt32();

    private async Task<string?> LastErrorAsync()
        => (await this.GetAsync("/api/v1/completion-notices")).GetProperty("items").EnumerateArray().Select(n => n.GetProperty("lastError").GetString()).SingleOrDefault();

    private async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 300; i++)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"It did not happen. Received: {string.Join(", ", this.received.Select(r => r.Path))}");
    }

    private sealed class Factory(string receiver) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
            => builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Persistence:Provider"] = "sqlite",
                ["Persistence:ConnectionString"] = TestSqlite.InMemory(),
                ["Completion:Endpoints:process:Url"] = receiver + "/done",
                ["Completion:Endpoints:process:Secret"] = Secret,
                ["Api:Auth:Require"] = "true",
                ["Api:Auth:ApiKeys:0:KeyHash"] = ApiKeyHasher.Hash(AdminKey),
                ["Api:Auth:ApiKeys:0:CallerId"] = "admin",
                ["Api:Auth:ApiKeys:0:Roles:0"] = AuthConstants.AdminRole,
                ["Api:Auth:ApiKeys:1:KeyHash"] = ApiKeyHasher.Hash(DeveloperKey),
                ["Api:Auth:ApiKeys:1:CallerId"] = "developer",
                ["Api:Auth:ApiKeys:1:Roles:0"] = AuthConstants.DeveloperRole,
            }));
    }
}
