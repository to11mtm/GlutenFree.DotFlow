namespace Workflow.Benchmarks.Scenarios;

using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Modules.Abstractions;
using Workflow.Persistence.Abstractions;

/// <summary>The API host as it is, on an in-memory transport: no sockets, but everything else, live events included.</summary>
internal static class ApiScenarios
{
    public static async Task ApiAsync(Options options, Report report)
    {
        foreach (var kind in options.List("store", "sqlite,postgres,sqlserver"))
        {
            await using var store = await Store.OpenAsync(kind);
            await using var app = new App(store);
            using var client = app.CreateClient();
            client.Timeout = TimeSpan.FromMinutes(5);
            var workflows = app.Services.GetRequiredService<IWorkflowRepository>();
            var short1 = Workflows.Chain(1);
            var chain = Workflows.Chain(10);
            var loop = Workflows.Loop(200);
            foreach (var definition in new[] { short1, chain, loop })
            {
                await workflows.CreateAsync(definition);
            }

            var calls = options.Number("calls", 200, 3);
            foreach (var definition in new[] { short1, chain })
            {
                report.Add($"execute/sync, {definition.Name}, {kind}", await Measure.CallsAsync(calls / 4, calls, () => PostAsync(client, $"api/v1/workflows/{definition.Id}/execute/sync")));
                report.Add($"execute, {definition.Name}, {kind}", await Measure.CallsAsync(calls / 4, calls, () => PostAsync(client, $"api/v1/workflows/{definition.Id}/execute")));
                await Task.Delay(1000);
            }

            // Many callers at once, and what is still to be done when they all have their answer.
            var many = options.Number("many", kind.StartsWith("sqlite", StringComparison.Ordinal) ? 200 : 2000, 10);
            var before = Probe.Read();
            var clock = Stopwatch.StartNew();
            await Parallel.ForEachAsync(Enumerable.Range(0, many), new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (_, _) => await PostAsync(client, $"api/v1/workflows/{chain.Id}/execute"));
            var accepted = clock.Elapsed.TotalSeconds;
            while (Convert.ToInt64((await store.QueryAsync("SELECT count(*) FROM executions WHERE completed_at IS NULL"))[0][0]) > 0)
            {
                await Task.Delay(20);
            }

            report.Add($"execute, 32 at once, {chain.Name}, {kind}", new Dictionary<string, object?>
            {
                ["runs"] = many,
                ["acceptedPerSecond"] = many / accepted,
                ["runsPerSecond"] = many / clock.Elapsed.TotalSeconds,
                ["statementsPerRun"] = Probe.Read().Since(before).Statements / (double)many,
            });

            var looped = (await PostAsync(client, $"api/v1/workflows/{loop.Id}/execute/sync")).GetProperty("executionId").GetGuid();
            await SizeAsync(report, client, $"status of a loop over 200, {kind}", $"api/v1/executions/{looped}");
            await SizeAsync(report, client, $"nodes of a loop over 200, {kind}", $"api/v1/executions/{looped}/nodes");
            await SizeAsync(report, client, $"list of 50 runs, {kind}", $"api/v1/executions?workflowId={chain.Id}");
            await SizeAsync(report, client, $"workflow, {chain.Name}, {kind}", $"api/v1/workflows/{chain.Id}");

            // Nobody asks for anything: what the host still does.
            await Task.Delay(TimeSpan.FromSeconds(options.Smoke ? 1 : 5));
            var idle = options.Number("idle", 60, 5);
            before = Probe.Read();
            var cpu = Process.GetCurrentProcess().TotalProcessorTime;
            await Task.Delay(TimeSpan.FromSeconds(idle));
            report.Add($"idle, {kind}", new Dictionary<string, object?>
            {
                ["seconds"] = idle,
                ["statementsPerMinute"] = Probe.Read().Since(before).Statements * 60.0 / idle,
                ["cpuMsPerSecond"] = (Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMilliseconds / idle,
            });
        }
    }

    private static async Task<JsonElement> PostAsync(HttpClient client, string path)
    {
        using var response = await client.PostAsJsonAsync(path, new { });
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task SizeAsync(Report report, HttpClient client, string name, string path)
    {
        var size = (await client.GetByteArrayAsync(path)).Length;
        var row = await Measure.CallsAsync(5, 30, () => client.GetByteArrayAsync(path));
        row["responseKb"] = size / 1024.0;
        report.Add(name, row);
    }

    private sealed class App(Store store) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Persistence:Provider", store.IsPostgres ? "postgres" : store.IsSqlServer ? "sqlserver" : "sqlite");
            builder.UseSetting("Persistence:ConnectionString", store.ConnectionString);
            builder.UseSetting("Completion:Endpoints:shop:Url", "http://127.0.0.1:9/");
            builder.UseSetting("Completion:Endpoints:shop:Secret", "a secret that is only for the benchmark, 32+");
            builder.ConfigureServices(services => services.AddSingleton<IWorkflowModule, PassModule>());
        }
    }
}
