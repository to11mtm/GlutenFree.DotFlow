namespace Workflow.Benchmarks.Scenarios;

using System.Diagnostics;
using Workflow.Core.Models;

/// <summary>Whole runs on one server.</summary>
internal static class RunScenarios
{
    private const string Stores = "none,sqlite,sqlite-no-wal,postgres,sqlserver";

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
                var runs = options.Number("runs", (kind == "none" ? 40 : !kind.StartsWith("sqlite", StringComparison.Ordinal) ? 20 : 1) * Math.Max(25, atOnce), 8);
                report.Add($"{shape}, {kind}, {atOnce} at once", await Measure.RunsAsync(host, definition, runs / 2, options.Number("rounds", kind.StartsWith("sqlite", StringComparison.Ordinal) ? 3 : 5, 1), runs, atOnce));
            }
        }
    }

    /// <summary>
    /// Every store with every shape and load, to compare the stores. Each cell takes about as long, however slow the store is, and the stores take
    /// turns in each pass, so that a machine that gets slower meanwhile does no harm to one of them. <see cref="Table"/> makes tables of it.
    /// </summary>
    public static async Task MatrixAsync(Options options, Report report)
    {
        var stores = options.List("store", options.Smoke ? "none,sqlserver" : "none,postgres,sqlserver,sqlserver-snapshot");
        var rounds = options.Number("rounds", 3, 1);
        var seconds = options.Number("seconds", 6, 1);
        for (var pass = 1; pass <= options.Number("passes", 3, 1); pass++)
        {
            foreach (var shape in options.List("shape", options.Smoke ? "chain10" : "chain1,chain10,wide100"))
            {
                foreach (var kind in stores)
                {
                    await using var store = await Store.OpenAsync(kind);
                    await using var host = await Host.StartAsync(store, Settings(options));
                    var definitions = new List<WorkflowDefinition>();
                    for (var i = 0; i < options.Number("workflows", 1, 2); i++)
                    {
                        definitions.Add(await host.SaveAsync(Workflows.All[shape]()));
                    }

                    await Measure.RoundAsync(host, definitions, 20, 4); // compiles most of what is needed
                    foreach (var atOnce in options.Numbers("at-once", "1,8,32,128", "4"))
                    {
                        // Grows until it takes a second: that warms up, and tells how many runs fit into the time.
                        var (runs, speed) = (atOnce * 2, 0.0);
                        for (var clock = System.Diagnostics.Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < (options.Smoke ? 0.1 : 2);)
                        {
                            var (took, _) = await Measure.RoundAsync(host, definitions, runs, atOnce);
                            speed = runs / took;
                            runs = took < 1 ? runs * 2 : runs;
                        }

                        var each = Math.Max(atOnce * 2, (int)(speed * seconds / rounds));
                        var deadlocks = await store.DeadlocksAsync();
                        var row = await Measure.RunsAsync(host, definitions, atOnce, rounds, each, atOnce);
                        row["deadlocks"] = await store.DeadlocksAsync() - deadlocks;
                        row["store"] = kind;
                        row["shape"] = shape;
                        row["pass"] = pass;
                        row["workflows"] = definitions.Count;
                        report.Add($"{shape}, {kind}, {atOnce} at once, pass {pass}", row);
                    }
                }
            }
        }
    }

    /// <summary>One row every 10 seconds, so a slowdown after the first executors stop is seen.</summary>
    public static async Task SustainedAsync(Options options, Report report)
    {
        foreach (var kind in options.List("store", "postgres"))
        {
            foreach (var grace in options.Numbers("stay", "60,0", "1"))
            {
                await using var store = await Store.OpenAsync(kind);
                await using var host = await Host.StartAsync(store, Settings(options) with { Grace = TimeSpan.FromSeconds(grace) });
                var definition = await host.SaveAsync(Workflows.All[options.Text("shape", "chain10")]());
                await Measure.RoundAsync(host, definition, 200, 8);
                var clock = Stopwatch.StartNew();
                var until = TimeSpan.FromSeconds(options.Number("seconds", 120, 4));
                var step = TimeSpan.FromSeconds(options.Smoke ? 2 : 10);
                var ids = new System.Collections.Concurrent.ConcurrentBag<Guid>();
                for (var slot = 1; clock.Elapsed < until; slot++)
                {
                    var times = new System.Collections.Concurrent.ConcurrentBag<double>();
                    var (from, cpu, paused) = (clock.Elapsed, Process.GetCurrentProcess().TotalProcessorTime, GC.GetTotalPauseDuration());
                    await Task.WhenAll(Enumerable.Range(0, options.Number("at-once", 32, 4)).Select(_ => Task.Run(async () =>
                    {
                        while (clock.Elapsed < slot * step)
                        {
                            var run = await host.RunAsync(definition).ConfigureAwait(false);
                            times.Add(run.TotalMs);
                            ids.Add(run.Id);
                        }
                    })));
                    var seconds = (clock.Elapsed - from).TotalSeconds;
                    report.Add($"{kind}, executors stay {grace} s, until second {slot * step.TotalSeconds:0}", new Dictionary<string, object?>
                    {
                        ["runs"] = times.Count,
                        ["runsPerSecond"] = times.Count / seconds,
                        ["p50Ms"] = Measure.Percentile(times, 50),
                        ["p99Ms"] = Measure.Percentile(times, 99),
                        ["cpuCores"] = (Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalSeconds / seconds,
                        ["gcPauseMs"] = (GC.GetTotalPauseDuration() - paused).TotalMilliseconds,
                        ["heapMb"] = GC.GetTotalMemory(false) / 1048576.0,
                    });
                }

                await host.SavedAsync(ids); // or the store is deleted while it is still being written
            }
        }
    }

    public static async Task PayloadAsync(Options options, Report report)
    {
        foreach (var kind in options.List("store", "none,sqlite,postgres,sqlserver"))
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
        // Whichever level came first would also pay for the compiler.
        await using (var none = await Store.OpenAsync("none"))
        await using (var first = await Host.StartAsync(none, Settings(options)))
        {
            await Measure.RoundAsync(first, Workflows.Chain(10), options.Number("warmup", 10_000, 5), 16);
        }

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
        foreach (var kind in options.List("store", "sqlite,sqlite-no-wal,postgres,sqlserver"))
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

                if (store.IsPostgres || store.IsSqlServer)
                {
                    foreach (var statement in await store.QueryAsync(store.IsPostgres
                        ? "SELECT calls, round(mean_exec_time::numeric, 4)::float8, left(regexp_replace(query, '\\s+', ' ', 'g'), 110) FROM pg_stat_statements WHERE calls >= 100 ORDER BY calls * mean_exec_time DESC LIMIT 25"
                        : "SELECT TOP 25 s.execution_count, s.total_elapsed_time / 1000.0 / s.execution_count, LEFT(REPLACE(REPLACE(REPLACE(SUBSTRING(t.text, CHARINDEX(')', t.text) * CASE WHEN t.text LIKE '(@%' THEN 1 ELSE 0 END + 1, 400), CHAR(13), ''), CHAR(10), ' '), CHAR(9), ''), 110) "
                          + "FROM sys.dm_exec_query_stats s CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) t WHERE s.execution_count >= 100 ORDER BY s.total_elapsed_time DESC"))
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

        // A timer of 30 s for its last writes holds on to a stopped executor.
        var settle = TimeSpan.FromSeconds(options.Number("settle", 35, 1));
        foreach (var (kind, snapshots) in new[] { ("none", false), ("none", true), ("postgres", true), ("sqlserver", true) })
        {
            if (!options.List("store", "none,postgres,sqlserver").Contains(kind))
            {
                continue;
            }

            await using var store = await Store.OpenAsync(kind);
            await using var host = await Host.StartAsync(store, Settings(options) with { Grace = TimeSpan.Zero, Snapshots = snapshots });
            var definition = await host.SaveAsync(Workflows.All[options.Text("shape", "chain10")]());
            await Measure.RoundAsync(host, definition, runs / 5, 16);
            await Task.Delay(settle);
            var (live, bytes) = (Measure.LiveMb(), await store.BytesAsync());
            await Measure.RoundAsync(host, definition, runs, 16);
            await Task.Delay(settle);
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
