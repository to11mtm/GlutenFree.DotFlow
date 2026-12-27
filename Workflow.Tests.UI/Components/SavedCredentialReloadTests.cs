// <copyright file="SavedCredentialReloadTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.UI.Components;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Bunit;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Workflow.Tests.UI.Api;
using Workflow.Tests.UI.Scripts.Components;
using Workflow.UI.Client.Api;
using Workflow.UI.Client.Api.Dtos;
using Workflow.UI.Client.Execution.State;
using Workflow.UI.Client.Pages;
using Workflow.UI.Client.Services;
using Xunit;

/// <summary>
/// A reload (or a direct link) starts the app with an empty <see cref="AuthState"/>. A credential
/// saved with "Remember on this device" must be back before the first page sends its first request,
/// whichever page that is.
/// </summary>
public sealed class SavedCredentialReloadTests : TestContext
{
    private readonly AuthState auth = new();
    private readonly InMemoryLocalStorage storage = new();
    private readonly FakeHttpMessageHandler api;

    public SavedCredentialReloadTests()
    {
        this.JSInterop.Mode = JSRuntimeMode.Loose;

        // Like an API with Api:Auth:Require=true: no credential, no answer.
        var page = new PageDto<WorkflowSummaryDto>(
            new List<WorkflowSummaryDto>
            {
                new(Guid.NewGuid(), "order-pipeline", null, "1.4.0", new List<string>(), 12, null, DateTimeOffset.UtcNow),
            },
            1, 1, 20, 1);
        var json = JsonSerializer.Serialize(page, ApiHttp.Json);
        this.api = new FakeHttpMessageHandler(req => Credential(req) is null
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        var client = new HttpClient(new AuthMessageHandler(this.auth) { InnerHandler = this.api })
        {
            BaseAddress = new Uri("http://localhost/"),
        };

        this.Services.AddSingleton(this.auth);
        this.Services.AddSingleton<ILocalStorage>(this.storage);
        this.Services.AddSingleton(new ToastService());
        this.Services.AddSingleton(new WorkflowsClient(client));
        this.Services.AddSingleton(new ExecutionsClient(client));
        this.Services.AddSingleton(new SystemClient(client));
        this.Services.AddSingleton(new VariablesClient(client));
        this.Services.AddSingleton(new Workflow.UI.Client.Designer.State.WorkflowImportHandoff());
        this.Services.AddSingleton<IFileDownloader>(new NoopFileDownloader());
    }

    [Theory]
    [InlineData("dotflow.token", "jwt-abc", "Bearer jwt-abc")]
    [InlineData("dotflow.apikey", "key-abc", "key-abc")]
    public async Task ReloadOnTheWorkflowList_SendsTheSavedCredential_FromTheFirstRequest(string key, string saved, string expected)
    {
        this.storage.Store[key] = saved;

        await this.StartAppAsync();
        var cut = this.RenderComponent<WorkflowList>();

        cut.WaitForAssertion(() => this.api.Requests.Should().NotBeEmpty());
        this.api.Requests.Select(Credential).Should().OnlyContain(c => c == expected);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("order-pipeline"));
    }

    [Theory]
    [InlineData("dotflow.token", "jwt-abc", "#token")]
    [InlineData("dotflow.apikey", "key-abc", "#apikey")]
    public async Task Settings_ShowsTheRestoredCredential(string key, string saved, string field)
    {
        this.UsePageServices("http://localhost");
        this.storage.Store[key] = saved;

        await this.StartAppAsync();
        var cut = this.RenderComponent<Settings>();

        cut.WaitForAssertion(() => cut.Find(field).GetAttribute("value").Should().Be(saved));
    }

    [Fact]
    public async Task OpeningSettings_KeepsACredentialThatWasNotSaved()
    {
        this.UsePageServices("http://localhost");
        this.storage.Store["dotflow.token"] = "old-saved";
        await this.StartAppAsync();
        this.auth.SetApiKey("only-this-session");

        var cut = this.RenderComponent<Settings>();

        cut.WaitForAssertion(() => cut.Find("#apikey").GetAttribute("value").Should().Be("only-this-session"));
        this.auth.Token.Should().BeNull();
    }

    [Fact]
    public async Task ReloadOnTheMonitor_ConnectsToTheHubWithTheSavedJwt()
    {
        using var hub = new TcpListener(IPAddress.Loopback, 0);
        hub.Start();
        var firstRequest = ReadHeadersAsync(hub);
        this.UsePageServices($"http://127.0.0.1:{((IPEndPoint)hub.LocalEndpoint).Port}");
        this.storage.Store["dotflow.token"] = "jwt-abc";

        await this.StartAppAsync();
        this.RenderComponent<ExecutionMonitor>();

        var headers = await firstRequest.WaitAsync(TimeSpan.FromSeconds(30));
        headers.Should().Contain("/hubs/workflow/negotiate").And.Contain("Authorization: Bearer jwt-abc");
    }

    [Fact]
    public async Task BlockedStorage_StartsTheAppWithoutACredential()
    {
        await SavedCredential.RestoreAsync(this.auth, new BlockedStorage());

        this.auth.HasCredential.Should().BeFalse();
    }

    /// <summary><c>Program.cs</c> only runs in a browser, so this reads it instead of running it.</summary>
    [Fact]
    public void Program_RestoresTheCredential_BeforeTheFirstPageRenders()
    {
        var program = File.ReadAllText(Path.Combine(RepoRoot(), "Workflow.UI", "Workflow.UI.Client", "Program.cs"));

        var restore = program.IndexOf("SavedCredential.RestoreAsync(", StringComparison.Ordinal);
        restore.Should().BePositive();
        program.IndexOf(".RunAsync()", StringComparison.Ordinal).Should().BeGreaterThan(restore);
    }

    private static string RepoRoot([CallerFilePath] string path = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", ".."));

    /// <summary>Reads the first request's headers and refuses it, like a hub that wants a sign-in.</summary>
    private static async Task<string> ReadHeadersAsync(TcpListener listener)
    {
        using var connection = await listener.AcceptTcpClientAsync();
        var stream = connection.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var headers = new StringBuilder();
        while (await reader.ReadLineAsync() is { Length: > 0 } line)
        {
            headers.AppendLine(line);
        }

        await stream.WriteAsync("HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
        return headers.ToString();
    }

    private static string? Credential(HttpRequestMessage req)
        => req.Headers.Authorization?.ToString()
            ?? (req.Headers.TryGetValues(AuthMessageHandler.ApiKeyHeader, out var values) ? values.Single() : null);

    private void UsePageServices(string baseUrl)
    {
        var options = new ApiClientOptions { BaseUrl = baseUrl };
        this.Services.AddSingleton(options);
        this.Services.AddSingleton(new RealTimeClient(options, this.auth));
        this.Services.AddSingleton(new MonitorState());
    }

    /// <summary>What <c>Program.cs</c> does between building the host and running it.</summary>
    private Task StartAppAsync() => SavedCredential.RestoreAsync(this.auth, this.storage);

    private sealed class BlockedStorage : ILocalStorage
    {
        public ValueTask<string?> GetAsync(string key) => throw new JSException("SecurityError");

        public ValueTask SetAsync(string key, string value) => throw new JSException("SecurityError");

        public ValueTask RemoveAsync(string key) => throw new JSException("SecurityError");
    }
}
