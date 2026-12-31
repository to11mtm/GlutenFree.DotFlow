namespace Workflow.Benchmarks;

using System.Collections.Concurrent;
using System.Diagnostics;
using LinqToDB.Metrics;

/// <summary>Counts what linq2db sends to the database, and times the calls to the stores.</summary>
internal static class Probe
{
    private static readonly ConcurrentDictionary<string, Tally> Tallies = new(StringComparer.Ordinal);
    private static readonly long[] Activities = new long[Enum.GetValues<ActivityID>().Cast<int>().Max() + 1];

    public static void Install() => ActivityService.AddFactory(id =>
    {
        Interlocked.Increment(ref Activities[(int)id]);
        return null;
    });

    public static async Task<T> TimeAsync<T>(string name, Func<Task<T>> call)
    {
        var from = Stopwatch.GetTimestamp();
        try
        {
            return await call().ConfigureAwait(false);
        }
        finally
        {
            Tallies.GetOrAdd(name, _ => new Tally()).Add(Stopwatch.GetTimestamp() - from);
        }
    }

    public static Task TimeAsync(string name, Func<Task> call) => TimeAsync(name, async () =>
    {
        await call().ConfigureAwait(false);
        return true;
    });

    public static ProbeState Read() => new(
        (long[])Activities.Clone(),
        Tallies.ToDictionary(t => t.Key, t => t.Value.Read(), StringComparer.Ordinal));

    private sealed class Tally
    {
        private long calls;
        private long ticks;

        public void Add(long elapsed)
        {
            Interlocked.Increment(ref this.calls);
            Interlocked.Add(ref this.ticks, elapsed);
        }

        public (long Calls, long Ticks) Read() => (Interlocked.Read(ref this.calls), Interlocked.Read(ref this.ticks));
    }
}

internal sealed record ProbeState(long[] Activities, IReadOnlyDictionary<string, (long Calls, long Ticks)> Calls)
{
    /// <summary>Statements sent to the database. BEGIN and COMMIT aren't among them.</summary>
    public long Statements => this.Sum(n => n.StartsWith("CommandExecute", StringComparison.Ordinal));

    public long Opened => this.Sum(n => n.StartsWith("ConnectionOpen", StringComparison.Ordinal));

    public ProbeState Since(ProbeState before) => new(
        this.Activities.Zip(before.Activities, (a, b) => a - b).ToArray(),
        this.Calls.ToDictionary(
            c => c.Key,
            c => before.Calls.TryGetValue(c.Key, out var old) ? (c.Value.Calls - old.Calls, c.Value.Ticks - old.Ticks) : c.Value,
            StringComparer.Ordinal));

    public IEnumerable<(string Name, long Count)> Raw()
        => this.Activities.Select((count, id) => (((ActivityID)id).ToString(), count)).Where(a => a.count != 0);

    private long Sum(Func<string, bool> which) => this.Raw().Where(a => which(a.Name)).Sum(a => a.Count);
}
