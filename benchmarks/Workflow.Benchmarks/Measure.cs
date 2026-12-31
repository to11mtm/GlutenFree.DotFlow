namespace Workflow.Benchmarks;

using System.Diagnostics;
using Workflow.Core.Models;

/// <summary>Measures rounds of runs, with a fixed number of them under way at a time.</summary>
internal static class Measure
{
    public static Task<Dictionary<string, object?>> RunsAsync(Host host, WorkflowDefinition definition, int warmUp, int rounds, int runs, int atOnce, Action<Dictionary<string, object?>>? more = null)
        => RunsAsync(host, new[] { definition }, warmUp, rounds, runs, atOnce, more);

    public static async Task<Dictionary<string, object?>> RunsAsync(Host host, IReadOnlyList<WorkflowDefinition> definitions, int warmUp, int rounds, int runs, int atOnce, Action<Dictionary<string, object?>>? more = null)
    {
        await RoundAsync(host, definitions, warmUp, atOnce);

        var speeds = new List<double>();
        var totals = new List<double>();
        var starts = new List<double>();
        var saves = new List<double>();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var before = Probe.Read();
        var checkpointBytes = host.Ownership?.CheckpointBytes ?? 0;
        var allocated = GC.GetTotalAllocatedBytes(true);
        var collections = Enumerable.Range(0, 3).Select(GC.CollectionCount).ToArray();
        var paused = GC.GetTotalPauseDuration();
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;

        for (var round = 0; round < rounds; round++)
        {
            var (seconds, times) = await RoundAsync(host, definitions, runs, atOnce);
            speeds.Add(runs / seconds);
            totals.AddRange(times.Select(t => t.TotalMs));
            starts.AddRange(times.Select(t => t.StartMs));
            if (host.History is { } history)
            {
                saves.AddRange(times.Select(t => RunTimes.Ms(t.From, history.Ended[t.Id])));
            }
        }

        var all = rounds * runs;
        var used = Probe.Read().Since(before);
        var row = new Dictionary<string, object?>
        {
            ["runs"] = all,
            ["atOnce"] = atOnce,
            ["runsPerSecond"] = Median(speeds),
            ["runsPerSecondMin"] = speeds.Min(),
            ["runsPerSecondMax"] = speeds.Max(),
            ["p50Ms"] = Percentile(totals, 50),
            ["p95Ms"] = Percentile(totals, 95),
            ["p99Ms"] = Percentile(totals, 99),
            ["startP50Ms"] = Percentile(starts, 50),
            ["startP99Ms"] = Percentile(starts, 99),
            ["savedP50Ms"] = saves.Count == 0 ? null : Percentile(saves, 50),
            ["savedP99Ms"] = saves.Count == 0 ? null : Percentile(saves, 99),
            ["allocatedKbPerRun"] = (GC.GetTotalAllocatedBytes(true) - allocated) / 1024.0 / all,
            ["cpuMsPerRun"] = (Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMilliseconds / all,
            ["gen0"] = GC.CollectionCount(0) - collections[0],
            ["gen1"] = GC.CollectionCount(1) - collections[1],
            ["gen2"] = GC.CollectionCount(2) - collections[2],
            ["gcPauseMs"] = (GC.GetTotalPauseDuration() - paused).TotalMilliseconds,
            ["statementsPerRun"] = used.Statements / (double)all,
            ["connectionsPerRun"] = used.Opened / (double)all,
        };

        if (host.History is { NodesLost: > 0 } lossy)
        {
            row["nodeRecordsLost"] = lossy.NodesLost;
        }

        if (host.Ownership is { } ownership && ownership.CheckpointBytes > checkpointBytes)
        {
            row["checkpointKbPerRun"] = (ownership.CheckpointBytes - checkpointBytes) / 1024.0 / all;
        }

        // Time within a call to a store, summed over the calls of a run. Calls of one run can overlap.
        row["storeCalls"] = used.Calls
            .Where(c => c.Value.Calls > 0)
            .OrderBy(c => c.Key, StringComparer.Ordinal)
            .ToDictionary(c => c.Key, c => (object?)$"{c.Value.Calls / (double)all:0.##} x {c.Value.Ticks * 1000.0 / Stopwatch.Frequency / c.Value.Calls:0.###} ms");
        more?.Invoke(row);
        return row;
    }

    /// <summary>Starts this many runs, at most so many at once; the time until everything about them is saved.</summary>
    public static Task<(double Seconds, RunTimes[] Times)> RoundAsync(Host host, WorkflowDefinition definition, int runs, int atOnce)
        => RoundAsync(host, new[] { definition }, runs, atOnce);

    /// <summary>The same with several workflows, which take turns.</summary>
    public static async Task<(double Seconds, RunTimes[] Times)> RoundAsync(Host host, IReadOnlyList<WorkflowDefinition> definitions, int runs, int atOnce)
    {
        var times = new RunTimes[runs];
        var next = -1;
        var clock = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, Math.Min(atOnce, runs)).Select(_ => Task.Run(async () =>
        {
            for (var i = Interlocked.Increment(ref next); i < runs; i = Interlocked.Increment(ref next))
            {
                times[i] = await host.RunAsync(definitions[i % definitions.Count]).ConfigureAwait(false);
            }
        })));
        await host.SavedAsync(times.Select(t => t.Id));
        return (clock.Elapsed.TotalSeconds, times);
    }

    /// <summary>Repeats one call and says how long it took.</summary>
    public static async Task<Dictionary<string, object?>> CallsAsync(int warmUp, int calls, Func<Task> call)
    {
        for (var i = 0; i < warmUp; i++)
        {
            await call();
        }

        var times = new List<double>(calls);
        var before = Probe.Read();
        var allocated = GC.GetTotalAllocatedBytes(true);
        for (var i = 0; i < calls; i++)
        {
            var from = Stopwatch.GetTimestamp();
            await call();
            times.Add(RunTimes.Ms(from, Stopwatch.GetTimestamp()));
        }

        return new Dictionary<string, object?>
        {
            ["calls"] = calls,
            ["p50Ms"] = Percentile(times, 50),
            ["p95Ms"] = Percentile(times, 95),
            ["maxMs"] = times.Max(),
            ["allocatedKbPerCall"] = (GC.GetTotalAllocatedBytes(true) - allocated) / 1024.0 / calls,
            ["statementsPerCall"] = Probe.Read().Since(before).Statements / (double)calls,
        };
    }

    /// <summary>Lets several callers repeat a call for some time, and says how many calls that were and how long they took.</summary>
    /// <param name="atOnce">The number of callers.</param>
    /// <param name="time">How long, after a warm-up of half of it.</param>
    /// <param name="call">The call; it gets the number of its caller, from 0.</param>
    public static async Task<Dictionary<string, object?>> CallsAtOnceAsync(int atOnce, TimeSpan time, Func<int, Task> call)
    {
        async Task<List<double>[]> RepeatAsync(TimeSpan length)
        {
            var end = Stopwatch.GetTimestamp() + (long)(length.TotalSeconds * Stopwatch.Frequency);
            return await Task.WhenAll(Enumerable.Range(0, atOnce).Select(caller => Task.Run(async () =>
            {
                var times = new List<double>();
                while (Stopwatch.GetTimestamp() < end)
                {
                    var from = Stopwatch.GetTimestamp();
                    await call(caller).ConfigureAwait(false);
                    times.Add(RunTimes.Ms(from, Stopwatch.GetTimestamp()));
                }

                return times;
            })));
        }

        await RepeatAsync(time / 2);
        var clock = Stopwatch.StartNew();
        var all = (await RepeatAsync(time)).SelectMany(t => t).ToArray();
        return new Dictionary<string, object?>
        {
            ["calls"] = all.Length,
            ["atOnce"] = atOnce,
            ["callsPerSecond"] = all.Length / clock.Elapsed.TotalSeconds,
            ["p50Ms"] = Percentile(all, 50),
            ["p95Ms"] = Percentile(all, 95),
            ["maxMs"] = all.Max(),
        };
    }

    /// <summary>What the process still holds after a full collection.</summary>
    public static double LiveMb()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        return GC.GetTotalMemory(true) / 1048576.0;
    }

    public static double Median(IReadOnlyCollection<double> values) => Percentile(values, 50);

    public static double Percentile(IReadOnlyCollection<double> values, int percent)
    {
        var sorted = values.Order().ToArray();
        return sorted[Math.Clamp((int)Math.Ceiling(percent / 100.0 * sorted.Length) - 1, 0, sorted.Length - 1)];
    }
}
