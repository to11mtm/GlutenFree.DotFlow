// <copyright file="DemoCaller.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api.Demo;

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Processes.Store;

/// <summary>Something that the pretended system did.</summary>
/// <param name="At">When.</param>
/// <param name="Text">What.</param>
/// <param name="Task">The task it is about.</param>
internal sealed record DemoLine(DateTimeOffset At, string Text, Guid? Task = null);

/// <summary>
/// Plays the system that asks, such as DotFlow. It does so over HTTP with a key of its own, exactly like a real one, and gets its answers the same way.
/// </summary>
internal sealed class DemoCaller(IHttpClientFactory clients, SystemStore systems, Settings settings, TimeProvider time)
{
    private readonly ConcurrentWaits waits = new();
    private ImmutableList<DemoLine> lines = [];
    private HttpClient? client;
    private int build;

    /// <summary>Gets what it did, the newest first.</summary>
    public IReadOnlyList<DemoLine> Lines => this.lines;

    /// <summary>Gets a key and finds the way to this server.</summary>
    /// <param name="here">Where this server is.</param>
    /// <returns>A task.</returns>
    public async Task StartAsync(Uri here)
    {
        var made = clients.CreateClient();
        made.BaseAddress = here;
        made.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await systems.AddAsync(settings.Tenant, "demo", null, false, time.GetUtcNow()));
        this.client = made;
    }

    /// <summary>A price list arrives. Only one that changes a lot needs a decision: that is up to the system and not to the task service.</summary>
    /// <param name="rows">How many prices it changes.</param>
    /// <param name="askedBy">For whom.</param>
    /// <returns>Whether it worked.</returns>
    public async Task<bool> ImportAsync(int rows, string askedBy)
    {
        var count = rows.ToString("N0", CultureInfo.InvariantCulture);
        if (rows <= 1000)
        {
            this.Say($"A price list with {count} changes arrived. That is few, so it was loaded without asking.");
            return true;
        }

        var values = new
        {
            rows,
            added = rows / 23,
            changed = rows - (rows / 23) - (rows / 113),
            removed = rows / 113,
            last = 212,
            file = "prices.csv",
            sample = new[] { new { name = "Garden chair", old = 49.0, @new = 54.0 }, new { name = "Parasol", old = 120.0, @new = 99.5 }, new { name = "Flower pot", old = 8.0, @new = 80.0 } },
        };
        return await this.AskAsync("import-approval", "prices", values, askedBy, $"A price list with {count} changes arrived. That is a lot, so people are asked.", $"Loading {count} prices.", "The price list isn't loaded.");
    }

    /// <summary>A build is ready to go live.</summary>
    /// <param name="askedBy">Who wants to release it. They can't decide themselves.</param>
    /// <returns>Whether it worked.</returns>
    public async Task<bool> ReleaseAsync(string askedBy)
    {
        var version = $"1.8.{Interlocked.Increment(ref this.build) - 1}";
        var values = new { build = version, passed = 3812, failed = this.build % 2, live = "18:00", changes = new[] { new { what = "Faster search", by = "Sam" }, new { what = "New price list", by = "Priya" } } };
        return await this.AskAsync("release-approval", "web shop", values, askedBy, $"Build {version} is ready, so people are asked whether it goes live.", $"Build {version} goes live.", $"Build {version} doesn't go live.");
    }

    /// <summary>Takes an answer, as DotFlow does: the first one counts.</summary>
    /// <param name="token">What only the task service knows.</param>
    /// <param name="http">The request.</param>
    /// <returns>The answer to it.</returns>
    public async Task<IResult> TakeAsync(string token, HttpContext http)
    {
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted);
        if (!this.waits.TryTake(token, out var wait))
        {
            return Results.StatusCode(StatusCodes.Status410Gone);
        }

        var outcome = body.GetProperty("outcome").GetString();
        var by = string.Join(" and ", body.GetProperty("by").EnumerateArray().Select(b => b.GetProperty("person").GetString()));
        this.Say(
            body.GetProperty("agreed").GetBoolean() ? $"The answer arrived: yes, from {by}. {wait.Yes}"
                : outcome is "replaced" ? $"The answer arrived: a newer one took its place. {wait.No}"
                : $"The answer arrived: no, from {by}. {wait.No}",
            body.GetProperty("taskId").GetGuid());
        return Results.Accepted();
    }

    private async Task<bool> AskAsync(string type, string subject, object values, string askedBy, string text, string yes, string no)
    {
        if (this.client is null)
        {
            return false;
        }

        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        this.waits.Add(token, new(yes, no));
        using var response = await this.client.PostAsJsonAsync(
            "api/v1/tasks",
            new { type, key = token[..12], subject, order = time.GetUtcNow().ToUnixTimeMilliseconds(), askedBy, answerTo = new Uri(this.client.BaseAddress!, Demo.AnswerPath[1..] + token), values });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        if (!response.IsSuccessStatusCode)
        {
            this.Say($"{text} But the task service refused: {body.GetProperty("detail").GetString()}");
            return false;
        }

        this.Say(text, body.GetProperty("id").GetGuid());
        return true;
    }

    private void Say(string text, Guid? task = null) => ImmutableInterlocked.Update(ref this.lines, (all, line) => [line, .. all.Take(49)], new DemoLine(time.GetUtcNow(), text, task));

    private sealed record Wait(string Yes, string No);

    private sealed class ConcurrentWaits
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Wait> all = new();

        public void Add(string token, Wait wait) => this.all[token] = wait;

        public bool TryTake(string token, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Wait? wait) => this.all.TryRemove(token, out wait);
    }
}
