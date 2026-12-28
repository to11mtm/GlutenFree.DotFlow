namespace Workflow.Benchmarks;

using System.Globalization;
using System.Text.Json;

/// <summary>The results of <c>matrix</c> as Markdown: a table for each shape and number, stores down and loads across.</summary>
internal static class Table
{
    // What to show, how, and whether the spread between the passes matters.
    private static readonly (string Number, string Title, string Format, bool Spread)[] Shown =
    {
        ("runsPerSecond", "Runs per second", "#,0", true),
        ("p50Ms", "From the start call to the end of a run, p50 in ms", "#,0.0", true),
        ("p99Ms", "The same, p99 in ms", "#,0.0", true),
        ("savedP50Ms", "From the start call to the saved end, p50 in ms", "#,0.0", true),
        ("statementsPerRun", "Statements per run", "#,0.0", false),
        ("cpuMsPerRun", "Processor time of this process per run, in ms", "#,0.00", false),
        ("deadlocks", "Deadlocks that SQL Server ended, all passes together", "#,0", false),
        ("nodeRecordsLost", "Node records lost, all passes together", "#,0", false),
    };

    public static int Run(string[] paths)
    {
        var files = paths.SelectMany(p => Directory.Exists(p) ? Directory.GetFiles(p, "*-matrix*.jsonl").Order() : new[] { p }.AsEnumerable()).ToList();
        var lines = files.SelectMany(File.ReadLines).Where(l => l.Length > 0).Select(l => JsonSerializer.Deserialize<JsonElement>(l)).ToList();
        var rows = lines.Where(l => l.GetProperty("kind").GetString() == "result" && l.TryGetProperty("store", out _)).ToList();
        if (rows.Count == 0)
        {
            Console.Error.WriteLine("There are no results of 'matrix' in there.");
            return 1;
        }

        foreach (var machine in lines.Where(l => l.GetProperty("kind").GetString() == "machine")
            .Select(m => $"{m.GetProperty("commit")}, {m.GetProperty("logicalProcessors")} processors, {m.GetProperty("memoryGb")} GB, {m.GetProperty("os")}, {m.GetProperty("build")}").Distinct())
        {
            Console.WriteLine($"Measured at {machine}.\n");
        }

        var loads = rows.Select(r => r.GetProperty("atOnce").GetInt32()).Distinct().Order().ToList();
        var stores = rows.Select(r => r.GetProperty("store").GetString()!).Distinct().ToList();
        foreach (var shape in rows.GroupBy(r => (Shape: r.GetProperty("shape").GetString()!, Workflows: r.GetProperty("workflows").GetInt32())))
        {
            var title = shape.Key.Workflows == 1 ? shape.Key.Shape : $"{shape.Key.Shape}, {shape.Key.Workflows} workflows";
            Console.WriteLine($"## {title}\n");
            foreach (var (number, what, format, spread) in Shown)
            {
                var values = shape
                    .Where(r => r.TryGetProperty(number, out var v) && v.ValueKind == JsonValueKind.Number)
                    .ToLookup(r => (r.GetProperty("store").GetString()!, r.GetProperty("atOnce").GetInt32()), r => r.GetProperty(number).GetDouble());
                var total = number is "deadlocks" or "nodeRecordsLost";
                if (values.Count == 0 || (total && values.All(v => v.Sum() == 0)))
                {
                    continue;
                }

                Console.WriteLine($"**{what}**\n");
                Console.WriteLine($"| Store | {string.Join(" | ", loads.Select(l => $"{l} at once"))} |");
                Console.WriteLine($"| --- |{string.Concat(loads.Select(_ => " ---: |"))}");
                foreach (var store in stores.Where(s => loads.Any(l => values.Contains((s, l)))))
                {
                    Console.WriteLine($"| {store} | {string.Join(" | ", loads.Select(l => Cell(values[(store, l)].ToList(), format, spread, total)))} |");
                }

                Console.WriteLine();
            }
        }

        return 0;
    }

    // The median of the passes, and how far they are apart if that is more than a tenth.
    private static string Cell(List<double> values, string format, bool spread, bool total)
    {
        string Text(double value) => value.ToString(format, CultureInfo.InvariantCulture);
        if (values.Count == 0)
        {
            return string.Empty;
        }

        if (total)
        {
            return Text(values.Sum());
        }

        var median = Measure.Median(values);
        return spread && values.Max() - values.Min() > median * 0.1 ? $"{Text(median)} ({Text(values.Min())} to {Text(values.Max())})" : Text(median);
    }
}
