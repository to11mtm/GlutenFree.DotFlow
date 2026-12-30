// <copyright file="TestServer.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests.Api;

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Processes.Api;
using Processes.Store;

/// <summary>The real server, with its settings, on a database of its own.</summary>
public sealed class TestServer : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string> settings;

    internal TestServer(params (string Name, string Value)[] settings)
    {
        this.settings = new()
        {
            ["Types:Folder"] = Path.Combine(AppContext.BaseDirectory, "types"),
            ["Answers:Allowed:0"] = "https://dotflow.example/api/v1/signals/",

            // A test says when work is done. Otherwise it would wait, and sometimes not long enough.
            ["Work:Enabled"] = "false",
            ["SignIn:TriesPerMinute"] = "100000",
        };
        foreach (var (name, value) in settings)
        {
            this.settings[name] = value;
        }
    }

    /// <summary>Gets what the server logged as an error.</summary>
    internal ConcurrentQueue<string> Errors { get; } = new();

    /// <summary>Gets what the server warned about.</summary>
    internal ConcurrentQueue<string> Warnings { get; } = new();

    /// <summary>Gets the clock of the server.</summary>
    internal TestTime Time { get; } = new();

    /// <summary>Gets a setting that it was started with.</summary>
    /// <param name="name">The setting.</param>
    /// <returns>The value.</returns>
    internal string Setting(string name) => this.settings[name];

    internal ProcessesDatabase Database => this.Services.GetRequiredService<ProcessesDatabase>();

    /// <summary>Signs in as a system.</summary>
    /// <param name="name">Its name.</param>
    /// <param name="types">The types it may use.</param>
    /// <param name="mayPublish">Whether it may publish types.</param>
    /// <returns>A client with its key.</returns>
    public async Task<HttpClient> SystemAsync(string name = "dotflow", string[]? types = null, bool mayPublish = false)
    {
        var key = await this.Services.GetRequiredService<SystemStore>().AddAsync("default", name, types, mayPublish, DateTimeOffset.UtcNow);
        var client = this.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    /// <summary>Is a person, without signing in. <see cref="SignInTests"/> has the real ways.</summary>
    /// <param name="person">The person.</param>
    /// <param name="groups">Their groups.</param>
    /// <returns>A client.</returns>
    public HttpClient Person(string person, params string[] groups)
    {
        var client = this.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Person", person);
        client.DefaultRequestHeaders.Add("X-Test-Groups", groups);
        return client;
    }

    /// <inheritdoc/>
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        foreach (var (name, value) in this.settings)
        {
            builder.UseSetting(name, value);
        }

        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<ILoggerProvider>(new ErrorLog(this.Errors, this.Warnings));
            services.AddSingleton<TimeProvider>(this.Time);
            services.AddAuthentication("Either")
                .AddPolicyScheme("Either", null, o => o.ForwardDefaultSelector = http => http.Request.Headers.ContainsKey("X-Test-Person") ? "TestPerson" : Access.AnyScheme)
                .AddScheme<AuthenticationSchemeOptions, TestPersonHandler>("TestPerson", null);
        });
    }

    private sealed class ErrorLog(ConcurrentQueue<string> errors, ConcurrentQueue<string> warnings) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (this.IsEnabled(logLevel))
            {
                (logLevel == LogLevel.Warning ? warnings : errors).Enqueue($"{formatter(state, exception)} {exception}");
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class TestPersonHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var claims = this.Request.Headers["X-Test-Groups"].SelectMany(g => g!.Split(',')).Where(g => g.Length > 0).Select(g => new Claim(Access.GroupClaim, g.Trim()))
                .Append(new Claim(Access.PersonClaim, this.Request.Headers["X-Test-Person"].ToString()))
                .Append(new Claim(Access.TenantClaim, "default"))
                .Append(new Claim(Access.VerifiedClaim, "true"));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, this.Scheme.Name)), this.Scheme.Name)));
        }
    }
}

/// <summary>A clock that a test sets.</summary>
internal sealed class TestTime : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2027, 1, 14, 9, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => this.Now;
}

/// <summary>Short ways to talk to the server.</summary>
internal static class Talk
{
    public const string Owners = "local:data-owners";
    public const string Approvers = "local:release-approvers";
    public const string Signal = "https://dotflow.example/api/v1/signals/dfsignal1_abc";

    public static object Import(string key, int rows = 4212, string? subject = null, long? order = null, string? askedBy = null, string? answerTo = null, string type = "import-approval")
        => new { type, key, subject, order, askedBy, answerTo, values = new { rows, added = 180, changed = 3995, removed = 37, last = 212, file = "prices.csv", sample = new[] { new { name = "Garden chair", old = 49, @new = 54 } } } };

    public static object Release(string key, string build = "1.8.0", string? askedBy = null) => new { type = "release-approval", key, askedBy, values = new { build, passed = 3812, failed = 0, live = "18:00", changes = new[] { new { what = "Faster search", by = "Sam" } } } };

    public static async Task<(int Status, JsonElement Body)> SendAsync(this HttpClient client, HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : body as HttpContent ?? JsonContent.Create(body, options: new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }) };
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text));
    }

    public static Task<HttpResponseMessage> SendRawAsync(this HttpClient client, string path, object body) => client.PostAsJsonAsync(path, body);

    public static Task<(int Status, JsonElement Body)> Get(this HttpClient client, string path) => client.SendAsync(HttpMethod.Get, path);

    public static Task<(int Status, JsonElement Body)> Post(this HttpClient client, string path, object? body = null) => client.SendAsync(HttpMethod.Post, path, body ?? new { });

    public static Task<(int Status, JsonElement Body)> Put(this HttpClient client, string path, object body) => client.SendAsync(HttpMethod.Put, path, body);

    public static async Task<string> AskAsync(this HttpClient system, object request)
    {
        var (status, body) = await system.Post("/api/v1/tasks", request);
        return status is 200 or 201 ? body.Text("id") : throw new InvalidOperationException($"{status} {body}");
    }

    public static async Task<(int Status, JsonElement Body)> AnswerAsync(this HttpClient person, string id, string outcome, string? comment = null, string? onBehalfOf = null)
    {
        var (_, task) = await person.Get($"/api/v1/me/tasks/{id}");
        return await person.Post($"/api/v1/me/tasks/{id}/answer", new { outcome, comment, onBehalfOf, content = task.ValueKind == JsonValueKind.Object && task.TryGetProperty("content", out var c) ? c.GetString() : "?" });
    }

    public static string Text(this JsonElement element, string name) => element.GetProperty(name).GetString()!;

    public static IEnumerable<string> Each(this JsonElement element, string list, string name) => element.GetProperty(list).EnumerateArray().Select(e => e.Text(name));
}
