// <copyright file="NatsServer.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Messages;

using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Messaging;
using Workflow.Messaging.Nats;

/// <summary>A DotFlow server for tests with NATS, and what the tests ask it.</summary>
internal sealed class NatsServer : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string?> settings;
    private readonly Func<IMessageSourceKind, IMessageSourceKind> around;
    private HttpClient? client;

    /// <summary>Initializes a new instance of the <see cref="NatsServer"/> class.</summary>
    /// <param name="settings">Its settings.</param>
    /// <param name="around">Changes how NATS is listened to.</param>
    public NatsServer(Dictionary<string, string?> settings, Func<IMessageSourceKind, IMessageSourceKind>? around = null)
    {
        this.settings = settings;
        this.around = around ?? (k => k);
    }

    public HttpClient Client => this.client ??= this.CreateClient();

    public static object Node(string id, string module, object properties) => new { id, moduleId = module, name = id, properties };

    public static object Workflow(params object[] nodes) => new { name = "nats-" + Guid.NewGuid().ToString("N"), version = "1.0.0", nodes, connections = Array.Empty<object>() };

    public static object Started(string source) => Workflow(Node("m", "builtin.message", new { source }));

    public static async Task EventuallyAsync(Func<Task<bool>> what, string because, int seconds = 30)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (await what())
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException("It didn't happen: " + because);
    }

    public async Task<JsonElement> GetAsync(string path) => await this.Client.GetFromJsonAsync<JsonElement>("/api/v1/" + path);

    public async Task PutAsync(string path, object what)
    {
        var saved = await this.Client.PutAsJsonAsync("/api/v1/" + path, what);
        saved.IsSuccessStatusCode.Should().BeTrue(await saved.Content.ReadAsStringAsync());
    }

    public async Task<Guid> CreateAsync(object workflow)
    {
        var created = await this.Client.PostAsJsonAsync("/api/v1/workflows", workflow);
        created.IsSuccessStatusCode.Should().BeTrue(await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    public async Task<Guid> ExecuteAsync(Guid workflow)
        => (await (await this.Client.PostAsJsonAsync($"/api/v1/workflows/{workflow}/execute", new { })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("executionId").GetGuid();

    public async Task<int> RunsAsync(Guid workflow) => (await this.GetAsync($"executions?workflowId={workflow}&pageSize=1")).GetProperty("totalCount").GetInt32();

    public async Task<string> StateOfRunAsync(Guid run) => (await this.GetAsync($"executions/{run}/detail")).GetProperty("state").GetString()!;

    public async Task<List<(string? Id, string Outcome)>> MessagesAsync(string source)
        => (await this.GetAsync($"message-sources/{source}/messages?pageSize=50")).GetProperty("items").EnumerateArray()
            .Select(m => (m.GetProperty("messageId").GetString(), m.GetProperty("outcome").GetString()!)).ToList();

    public async Task<(string State, string? Problem)> SourceAsync(string id)
    {
        var receiver = (await this.GetAsync("message-sources")).EnumerateArray().Single(s => s.GetProperty("id").GetString() == id).GetProperty("receiver");
        return receiver.ValueKind == JsonValueKind.Null ? ("off", null) : (receiver.GetProperty("state").GetString()!, receiver.GetProperty("problem").GetString());
    }

    public Task ListeningAsync(string source, int seconds = 30)
        => EventuallyAsync(async () => (await this.SourceAsync(source)).State == "listening", $"{source} listens", seconds);

    /// <inheritdoc/>
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        foreach (var (key, value) in this.settings)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureTestServices(services =>
        {
            services.Remove(services.Single(s => s.ServiceType == typeof(IMessageSourceKind) && s.ImplementationType == typeof(NatsSourceKind)));

            // A minute is long for a test.
            services.AddSingleton(this.around(new NatsSourceKind { AckWait = TimeSpan.FromSeconds(3) }));
        });
    }
}
