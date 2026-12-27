namespace Workflow.Benchmarks;

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

/// <summary>
/// One JSON object per line in a file, the first of them about the machine, and a readable copy on stderr. Not stdout:
/// that is where the engine logs, and it is redirected when the cost of logging is measured.
/// </summary>
internal sealed class Report
{
    private readonly string path;
    private readonly string scenario;

    public Report(string scenario, Options options, string commandLine)
    {
        this.scenario = scenario;
        var folder = options.Text("out", "benchmark-results");
        Directory.CreateDirectory(folder);
        this.path = Path.Combine(folder, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{scenario}{(options.Smoke ? "-smoke" : string.Empty)}.jsonl");
        this.Write(new Dictionary<string, object?>
        {
            ["kind"] = "machine",
            ["command"] = commandLine,
            ["smoke"] = options.Smoke,
            ["at"] = DateTimeOffset.UtcNow.ToString("O"),
            ["commit"] = Commit(),
            ["cpu"] = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
            ["logicalProcessors"] = Environment.ProcessorCount,
            ["memoryGb"] = Math.Round(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824.0, 1),
            ["os"] = RuntimeInformation.OSDescription,
            ["runtime"] = RuntimeInformation.FrameworkDescription,
            ["serverGc"] = System.Runtime.GCSettings.IsServerGC,
#if DEBUG
            ["build"] = "Debug: these numbers mean nothing",
#else
            ["build"] = "Release",
#endif
        });
    }

    public void Add(string name, IReadOnlyDictionary<string, object?> values)
    {
        var row = new Dictionary<string, object?> { ["kind"] = "result", ["scenario"] = this.scenario, ["name"] = name };
        foreach (var (key, value) in values)
        {
            row[key] = value is double number ? Math.Round(number, 3) : value;
        }

        this.Write(row);
    }

    private static string Commit()
    {
        try
        {
            using var git = Process.Start(new ProcessStartInfo("git", "rev-parse --short HEAD") { RedirectStandardOutput = true });
            return git!.StandardOutput.ReadToEnd().Trim();
        }
        catch (Exception)
        {
            return "unknown";
        }
    }

    private void Write(Dictionary<string, object?> row)
    {
        File.AppendAllText(this.path, JsonSerializer.Serialize(row) + "\n");
        Console.Error.WriteLine($"--- {row.GetValueOrDefault("name") ?? this.path}");
        foreach (var (key, value) in row.Where(r => r.Key is not ("kind" or "scenario" or "name")))
        {
            if (value is IReadOnlyDictionary<string, object?> inner)
            {
                Console.Error.WriteLine($"  {key}: {string.Join(", ", inner.Select(i => $"{i.Key} {i.Value}"))}");
            }
            else if (value is not null)
            {
                Console.Error.WriteLine($"  {key}: {Convert.ToString(value, CultureInfo.InvariantCulture)}");
            }
        }
    }
}
