namespace Workflow.Benchmarks.Scenarios;

using System.Diagnostics;
using Workflow.Core.Models;

/// <summary>Whole runs on one server.</summary>
internal static class RunScenarios
{
    private const string Stores = "none,sqlite,sqlite-wal,postgres";

    public static async Task ShapesAsync(Options options, Report report)
    {
        foreach (var kind in options.List("store", Stores))
        {
            foreach (var shape in options.List("shape", "chain1,chain10,chain100,wide100,loop1000"))
            {
                await using var store = await Store.OpenAsync(kind);
                await using var host = await Host.StartAsync(store, Settings(options));
                var definition = await host.SaveAsync(Workflows.All[shape]());
                var large = shape is "loop1000";

                // On SQLite the node records of one run wait for one another, which takes a second for 100 of them.
                var runs = options.Number("runs", large ? 5 : shape is "chain1" or "chain10" ? (kind == "sqlite" ? 50 : 200) : (kind == "sqlite" ? 8 : 40), 2);
                report.Add($"{shape}, {kind}", await Measure.RunsAsync(host, definition, options.Number("warmup", Math.Max(3, runs / 2), 1), options.Number("rounds", 5, 1), runs, atOnce: 1));
            }
        }
    }

    public static async Task ConcurrencyAsync(Options options, Report report)
    {
        var shape = options.Text("shape", "chain10");
        foreach (var kind in options.List("store", Stores))
        {
            foreach (var atOnce in options.Numbers("at-once", "1,8,32,128", "4"))
            {
                await using var store = await Store.OpenAsync(kind);
                await using var host = await Host.StartAsync(store, Settings(options));
                var definition = await host.SaveAsync(Workflows.All[shape]());

                // SQLite is an order of magnitude slower than the others.
                var runs = options.Number("runs", (kind == "none" ? 40 : kind == "postgres" ? 20 : 1) * Math.Max(25, atOnce), 8);
                report.Add($"{shape}, {kind}, {atOnce} at once", await Measure.RunsAsync(host, definition, runs / 2, options.Number("rounds", kind.StartsWith("sqlite", StringComparison.Ordinal) ? 3 : 5, 1), runs, atOnce));
            }
        }
    }

    public static async Task PayloadAsync(Options options, Report report)
    {
        foreach (var kind in options.List("store", "none,sqlite,postgres"))
        {
            foreach (var bytes in options.Numbers("bytes", "1024,102400,5242880", "1024"))
            {
                await using var store = await Store.OpenAsync(kind);
                await using var host = await Host.StartAsync(store, Settings(options) with { Grace = TimeSpan.Zero });
                var definition = await host.SaveAsync(Workflows.Payload(bytes, 10));
                var runs = options.Number("runs", bytes > 1_000_000 ? 3 : 50, 2);
                var before = await store.BytesAsync();
                var row = await Measure.RunsAsync(host, definition, options.Number("warmup", bytes > 1_000_000 ? 1 : 25, 1), options.Number("rounds", 3, 1), runs, atOnce: 1);
                row["databaseKbPerRun"] = (await store.BytesAsync() - before) / 1024.0 / ((int)row["runs"]! + options.Number("warmup", bytes > 1_000_000 ? 1 : 25, 1));
                report.Add($"{bytes} bytes x 10 nodes, {kind}", row);
            }
        }
    }

    public static async Task EchoAsync(Options options, Report report)
    {
        foreach (var kind in options.List("store", "none,sqlite"))
        {
            foreach (var nodes in options.Numbers("nodes", "2,4,8,12,16", "2,4,8"))
            {
                await using var store = await Store.OpenAsync(kind);
                await using var host = await Host.StartAsync(store, Settings(options) with { Grace = TimeSpan.Zero });
                var definition = await host.SaveAsync(Workflows.Chain(nodes, module: "builtin.passthrough"));
                var before = await store.BytesAsync();
                var row = await Measure.RunsAsync(host, definition, 2, 1, options.Number("runs", 10, 2), atOnce: 1);
                row["databaseKbPerRun"] = (await store.BytesAsync() - before) / 1024.0 / ((int)row["runs"]! + 2);
                report.Add($"passthrough x {nodes}, {kind}", row);
            }
        }
    }

    /// <summary>Not about speed: does a loop with as many items as it may have finish?</summary>
    public static async Task LoopLimitAsync(Options options, Report report)
    {
        await using var store = await Store.OpenAsync("none");
        await using var host = await Host.StartAsync(store, Settings(options) with { LogLevel = "OFF" });
        foreach (var items in new[] { 9, 10, 11 })
        {
            string outcome;
            try
            {
                await host.RunAsync(Workflows.Loop(items, limit: 10));
                outcome = "completed";
            }
            catch (InvalidOperationException ex)
            {
                outcome = ex.Message;
            }

            report.Add($"{items} items, maxIterations 10", new Dictionary<string, object?> { ["outcome"] = outcome });
        }
    }

    public static async Task LoggingAsync(Options options, Report report)
    {
        foreach (var level in options.List("level", "OFF,ERROR,INFO"))
        {
            foreach (var atOnce in options.Numbers("at-once", "1,32", "4"))
            {
                await using var store = await Store.OpenAsync(options.Text("store", "none"));
                await using var host = await Host.StartAsync(store, Settings(options) with { LogLevel = level });
                var definition = await host.SaveAsync(Workflows.All[options.Text("shape", "chain10")]());
                var runs = options.Number("runs", 500, 5);
                report.Add($"{level}, {atOnce} at once", await Measure.RunsAsync(host, definition, runs / 2, options.Number("rounds", 5, 1), runs, atOnce));
            }
        }
    }

    /// <summary>The steps of a run that wait for one another, from the first call to the saved end.</summary>
    public static async Task PhasesAsync(Options options, Report report)
    {
        foreach (var kind in options.List("store", "sqlite,sqlite-wal,postgres"))
        {
            foreach (var shape in options.List("shape", "chain10"))
            {
                await using var store = await Store.OpenAsync(kind);
                await using var host = await Host.StartAsync(store, Settings(options));
                var definition = await host.SaveAsync(Workflows.All[shape]());
                await Measure.RoundAsync(host, definition, options.Number("warmup", kind == "sqlite" ? 30 : 200, 2), 1);
                var before = Probe.Read();
                var (_, times) = await Measure.RoundAsync(host, definition, options.Number("runs", kind == "sqlite" ? 100 : 300, 3), 1);
                var calls = Probe.Read().Since(before);
                double Each(string name) => calls.Calls.TryGetValue(name, out var c) && c.Calls > 0 ? c.Ticks * 1000.0 / Stopwatch.Frequency / times.Length : 0;

                var row = new Dictionary<string, object?>
                {
                    ["runs"] = times.Length,
                    ["startMs"] = times.Average(t => t.StartMs),
                    ["ofWhichAcceptMs"] = Each("history.accept"),
                    ["runToEndMs"] = times.Average(t => t.TotalMs - t.StartMs),
                    ["ofWhichBeginMs"] = Each("history.begin"),
                    ["nodeRecordsMs"] = Each("history.node"),
                    ["endToSavedMs"] = times.Average(t => RunTimes.Ms(t.Ended, host.History!.Ended[t.Id])),
                    ["ofWhichEndMs"] = Each("history.end"),
                    ["statementsPerRun"] = calls.Statements / (double)times.Length,
                    ["activity"] = calls.Raw().ToDictionary(a => a.Name, a => (object?)$"{a.Count / (double)times.Length:0.##}"),
                };
                report.Add($"{shape}, {kind}", row);

                if (kind == "postgres")
                {
                    foreach (var statement in await store.QueryAsync(
                        "SELECT calls, round(mean_exec_time::numeric, 4)::float8, left(regexp_replace(query, '\\s+', ' ', 'g'), 110) FROM pg_stat_statements WHERE calls >= 100 ORDER BY calls * mean_exec_time DESC LIMIT 25"))
                    {
                        report.Add($"statement in {shape}", new Dictionary<string, object?> { ["calls"] = statement[0], ["meanMs"] = statement[1], ["text"] = statement[2] });
                    }
                }
            }
        }
    }

    /// <summary>Executors stop at once here, so what is left is not the grace period.</summary>
    public static async Task GrowthAsync(Options options, Report report)
    {
        var runs = options.Number("runs", 5000, 50);
        foreach (var (kind, snapshots) in new[] { ("none", false), ("none", true), ("postgres", true) })
        {
            if (!options.List("store", "none,postgres").Contains(kind))
            {
                continue;
            }

            await using var store = await Store.OpenAsync(kind);
            await using var host = await Host.StartAsync(store, Settings(options) with { Grace = TimeSpan.Zero, Snapshots = snapshots });
            var definition = await host.SaveAsync(Workflows.All[options.Text("shape", "chain10")]());
            await Measure.RoundAsync(host, definition, runs / 5, 16);
            await Task.Delay(1000);
            var (live, bytes) = (Measure.LiveMb(), await store.BytesAsync());
            await Measure.RoundAsync(host, definition, runs, 16);
            await Task.Delay(1000);
            var after = Measure.LiveMb();
            report.Add($"{kind}, snapshots {(snapshots ? "kept (as in the API host)" : "off")}", new Dictionary<string, object?>
            {
                ["runs"] = runs,
                ["liveMb"] = after,
                ["kbPerRun"] = (after - live) * 1024 / runs,
                ["databaseKbPerRun"] = (await store.BytesAsync() - bytes) / 1024.0 / runs,
            });
        }

        // The same with the grace period of a minute: what a busy server carries around.
        await using var none = await Store.OpenAsync("none");
        await using var graceful = await Host.StartAsync(none, Settings(options) with { Snapshots = false });
        var chain = Workflows.All[options.Text("shape", "chain10")]();
        await Measure.RoundAsync(graceful, chain, runs / 5, 16);
        var start = Measure.LiveMb();
        await Measure.RoundAsync(graceful, chain, runs, 16);
        report.Add("none, finished executors in their grace period", new Dictionary<string, object?> { ["runs"] = runs, ["kbPerRun"] = (Measure.LiveMb() - start) * 1024 / runs });
    }

    internal static HostSettings Settings(Options options) => new()
    {
        LogLevel = options.Text("log", "ERROR"),
        Grace = TimeSpan.FromSeconds(options.Number("grace", 60, 60)),
        Snapshots = !options.Flag("no-snapshots"),
    };
}
