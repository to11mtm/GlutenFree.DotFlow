namespace Workflow.Benchmarks.Scenarios;

using System.Diagnostics;

/// <summary>Runs on cluster nodes that share one process, one machine and one database.</summary>
internal static class ClusterScenarios
{
    public static async Task ClusterAsync(Options options, Report report)
    {
        foreach (var kind in options.List("store", "postgres,sqlserver"))
        {
            foreach (var nodes in options.Numbers("nodes", "0,1,3", "0,1"))
            {
                await using var store = await Store.OpenAsync(kind);
                await using var host = await Host.StartAsync(store, RunScenarios.Settings(options) with { ClusterNodes = nodes });
                var definition = await host.SaveAsync(Workflows.All[options.Text("shape", "chain10")]());
                await Measure.RoundAsync(host, definition, options.Number("warmup", 500, 5), 8); // also places the shards
                foreach (var atOnce in options.Numbers("at-once", "1,32", "2"))
                {
                    var runs = options.Number("runs", atOnce == 1 ? 200 : 1000, 5);
                    report.Add(
                        $"{(nodes == 0 ? "no cluster" : $"{nodes} node(s)")}, {kind}, {atOnce} at once",
                        await Measure.RunsAsync(host, definition, runs / 5, options.Number("rounds", 5, 1), runs, atOnce));
                }
            }
        }
    }

    public static async Task CheckpointsAsync(Options options, Report report)
    {
        foreach (var kind in options.List("store", "postgres,sqlserver"))
        {
            foreach (var (name, make) in new (string, Func<bool, Core.Models.WorkflowDefinition>)[]
            {
                ("chain10", r => Workflows.Chain(10, r)),
                ("chain100", r => Workflows.Chain(100, r)),
                ("100 KB x 10", r => Workflows.Payload(102400, 10, r)),
                ("5 MB x 10", r => Workflows.Payload(5242880, 10, r)),
            })
            {
                if (options.Smoke && name.StartsWith('5'))
                {
                    continue;
                }

                foreach (var resumable in new[] { false, true })
                {
                    await using var store = await Store.OpenAsync(kind);
                    await using var host = await Host.StartAsync(store, RunScenarios.Settings(options) with { ClusterNodes = 1, Grace = TimeSpan.FromSeconds(1) });
                    var definition = await host.SaveAsync(make(resumable));
                    var runs = options.Number("runs", name.StartsWith('5') ? 3 : 40, 2);
                    report.Add($"{name}, {(resumable ? "resumes" : "doesn't resume")}, {kind}", await Measure.RunsAsync(host, definition, Math.Max(1, runs / 2), options.Number("rounds", 3, 1), runs, atOnce: 1));
                }
            }
        }
    }

    public static async Task ParkedAsync(Options options, Report report)
    {
        foreach (var (kind, nodes) in options.List("store", "postgres,sqlserver").SelectMany(k => options.Numbers("nodes", "0,1", "0,1").Select(n => (k, n))))
        {
            var where = $"{kind}, {(nodes == 0 ? "no cluster" : $"{nodes} node(s)")}";
            var many = options.Number("parked", 10_000, 20);
            await using (var store = await Store.OpenAsync(kind))
            await using (var host = await Host.StartAsync(store, RunScenarios.Settings(options) with { ClusterNodes = nodes, Grace = TimeSpan.Zero }))
            {
                var definition = await host.SaveAsync(Workflows.Waiting());
                await StartWaitingAsync(host, definition, Math.Max(5, many / 50), () => host.Waits!.Parked);
                await Task.Delay(1000);
                var empty = Measure.LiveMb();
                var before = Probe.Read();
                var clock = Stopwatch.StartNew();
                var ids = await StartWaitingAsync(host, definition, many, () => host.Waits!.Parked);
                var seconds = clock.Elapsed.TotalSeconds;
                await Task.Delay(1000);
                var used = Probe.Read().Since(before);
                var park = used.Calls["wait.park"];
                report.Add($"{many} parked, {where}", new Dictionary<string, object?>
                {
                    ["runs"] = many,
                    ["parkedPerSecond"] = many / seconds,
                    ["parkCallMs"] = park.Ticks * 1000.0 / Stopwatch.Frequency / park.Calls,
                    ["statementsPerRun"] = used.Statements / (double)many,
                    ["kbPerRun"] = (Measure.LiveMb() - empty) * 1024 / many,
                });

                // One at a time: from the call that stores the answer to the end of the run.
                var wakes = options.Number("wakes", 200, 5);
                var times = new List<double>();
                before = Probe.Read();
                foreach (var id in ids.Take(wakes))
                {
                    var from = Stopwatch.GetTimestamp();
                    await host.AnswerAsync(id, "wait", tell: true);
                    times.Add(RunTimes.Ms(from, await host.EndOf(id)));
                }

                await host.SavedAsync(ids.Take(wakes));
                report.Add($"wake one at a time with {many} parked, {where}", new Dictionary<string, object?>
                {
                    ["runs"] = wakes,
                    ["p50Ms"] = Measure.Percentile(times, 50),
                    ["p95Ms"] = Measure.Percentile(times, 95),
                    ["p99Ms"] = Measure.Percentile(times, 99),
                    ["statementsPerRun"] = Probe.Read().Since(before).Statements / (double)wakes,
                });

                // Answers that nobody is told about: only the scan finds them, 200 every 5 seconds.
                var unheard = ids.Skip(wakes).Take(options.Number("unheard", 1000, 5)).ToList();
                clock.Restart();
                foreach (var id in unheard)
                {
                    await host.AnswerAsync(id, "wait", tell: false);
                }

                await Task.WhenAll(unheard.Select(host.EndOf));
                report.Add($"{unheard.Count} answers found by the scan only, {where}", new Dictionary<string, object?> { ["runs"] = unheard.Count, ["seconds"] = clock.Elapsed.TotalSeconds });
            }

            // The same wait, but always "too close to its deadline" to be parked.
            var few = options.Number("in-memory", 1000, 10);
            await using (var store = await Store.OpenAsync(kind))
            await using (var host = await Host.StartAsync(store, RunScenarios.Settings(options) with { ClusterNodes = nodes, Grace = TimeSpan.Zero, ParkAhead = TimeSpan.FromDays(3650) }))
            {
                var definition = await host.SaveAsync(Workflows.Waiting());
                await StartWaitingAsync(host, definition, Math.Max(5, few / 10), () => Settled());
                await Task.Delay(1000);
                var empty = Measure.LiveMb();
                var from = Settled();
                await StartWaitingAsync(host, definition, few, () => Settled(), from);
                await Task.Delay(1000);
                report.Add($"{few} waiting in memory, {where}", new Dictionary<string, object?> { ["runs"] = few, ["kbPerRun"] = (Measure.LiveMb() - empty) * 1024 / few });

                static int Settled() => Probe.Read().Calls.TryGetValue("wait.settle", out var asked) ? (int)asked.Calls : 0;
            }
        }
    }

    private static async Task<List<Guid>> StartWaitingAsync(Host host, Core.Models.WorkflowDefinition definition, int runs, Func<int> arrived, int? already = null)
    {
        var from = already ?? arrived();
        var ids = new Guid[runs];
        await Parallel.ForEachAsync(Enumerable.Range(0, runs), new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (i, _) => ids[i] = await host.StartRunAsync(definition));
        var until = DateTime.UtcNow.AddMinutes(5);
        while (arrived() - from < runs)
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException($"Only {arrived() - from} of {runs} runs wait.");
            }

            await Task.Delay(10);
        }

        return ids.ToList();
    }
}
