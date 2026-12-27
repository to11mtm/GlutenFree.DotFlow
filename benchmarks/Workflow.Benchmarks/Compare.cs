namespace Workflow.Benchmarks;

using System.Text.Json;

/// <summary>Two results side by side: which numbers moved, and by how much.</summary>
internal static class Compare
{
    private static readonly string[] Numbers =
    {
        "runsPerSecond", "p50Ms", "p95Ms", "p99Ms", "savedP50Ms", "allocatedKbPerRun", "cpuMsPerRun", "statementsPerRun",
        "allocatedKbPerCall", "statementsPerCall", "liveMb", "kbPerRun", "databaseKbPerRun", "checkpointKbPerRun", "statementsPerMinute",
    };

    public static int Run(string before, string after)
    {
        var (old, now) = (Read(before), Read(after));
        Console.WriteLine("| What | Number | Before | After | Change |\n| --- | --- | ---: | ---: | ---: |");
        foreach (var (name, row) in now)
        {
            if (!old.TryGetValue(name, out var was))
            {
                Console.WriteLine($"| {name} | | not there | | |");
                continue;
            }

            foreach (var number in Numbers)
            {
                if (row.TryGetProperty(number, out var b) && b.ValueKind == JsonValueKind.Number
                    && was.TryGetProperty(number, out var a) && a.ValueKind == JsonValueKind.Number)
                {
                    var (x, y) = (a.GetDouble(), b.GetDouble());
                    Console.WriteLine($"| {name} | {number} | {x:0.###} | {y:0.###} | {(x == 0 ? "" : $"{(y - x) / x:+0.0%;-0.0%;0%}")} |");
                }
            }
        }

        return 0;
    }

    // A file, or a folder with several.
    private static Dictionary<string, JsonElement> Read(string path)
    {
        var rows = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var file in Directory.Exists(path) ? Directory.GetFiles(path, "*.jsonl").Order().ToArray() : new[] { path })
        {
            foreach (var line in File.ReadLines(file).Where(l => l.Length > 0))
            {
                var row = JsonSerializer.Deserialize<JsonElement>(line);
                if (row.GetProperty("kind").GetString() == "result")
                {
                    rows[$"{row.GetProperty("scenario").GetString()}: {row.GetProperty("name").GetString()}"] = row;
                }
            }
        }

        return rows;
    }
}
