namespace Workflow.Benchmarks;

using Workflow.Benchmarks.Micro;
using Workflow.Benchmarks.Scenarios;


/// <summary>Picks the scenario. A class with a name: the API host's own Program is needed to start that host.</summary>
internal static class Entry
{
    private static async Task<int> Main(string[] args)
    {
        var scenarios = new Dictionary<string, (string What, Func<Options, Report, Task> Run)>(StringComparer.OrdinalIgnoreCase)
        {
            ["shapes"] = ("one run at a time: 1, 10 and 100 nodes in a row, 100 side by side, a loop over 1,000 items", RunScenarios.ShapesAsync),
            ["concurrency"] = ("many runs at once: 1, 8, 32 and 128", RunScenarios.ConcurrencyAsync),
            ["matrix"] = ("every store with every shape and load, to compare the stores; 'table <folder>' makes tables of it", RunScenarios.MatrixAsync),
            ["sustained"] = ("the same load for minutes: what the 60 seconds that finished executors stay do to a busy server", RunScenarios.SustainedAsync),
            ["payload"] = ("outputs of 1 KB, 100 KB and 5 MB through 10 nodes", RunScenarios.PayloadAsync),
            ["echo"] = ("builtin.passthrough in a row: does each one store the same amount?", RunScenarios.EchoAsync),
            ["loop-limit"] = ("a loop with one item less than maxIterations, exactly as many, and one more", RunScenarios.LoopLimitAsync),
            ["wal"] = ("what PRAGMA journal_mode=WAL does to a file and to the shared in-memory databases of the tests", StoreScenarios.WalAsync),
            ["logging"] = ("the same runs with Akka's log level at ERROR and at INFO, as the API host has it", RunScenarios.LoggingAsync),
            ["phases"] = ("where the time of one run goes", RunScenarios.PhasesAsync),
            ["growth"] = ("what each finished run leaves behind in memory and in the database", RunScenarios.GrowthAsync),
            ["cluster"] = ("no cluster against 1 and 3 nodes in this process", ClusterScenarios.ClusterAsync),
            ["checkpoints"] = ("a workflow that resumes on failover against one that doesn't", ClusterScenarios.CheckpointsAsync),
            ["parked"] = ("parking and waking runs, and what they cost in memory", ClusterScenarios.ParkedAsync),
            ["due"] = ("the scans for due waits and for orphans, with 100 to 100,000 parked runs", StoreScenarios.DueAsync),
            ["history"] = ("lists, details and counts with 10,000 and 500,000 runs of history", StoreScenarios.HistoryAsync),
            ["variables"] = ("reading the stored variables at the start of a run", StoreScenarios.VariablesAsync),
            ["writes"] = ("saving variables and taking locks, by one and by many", StoreScenarios.WritesAsync),
            ["api"] = ("the whole API host in memory: start, execute/sync, status, and what it does when idle", ApiScenarios.ApiAsync),
        };

        if (args.Length == 0 || args[0] is "list" or "--help")
        {
            Console.WriteLine("dotnet run -c Release --project benchmarks/Workflow.Benchmarks -- <scenario> [--store none,sqlite,sqlite-no-wal,postgres,sqlserver] [--smoke] [--out folder]\n");
            foreach (var (name, (what, _)) in scenarios)
            {
                Console.WriteLine($"  {name,-12} {what}");
            }

            Console.WriteLine($"  {"micro",-12} small pieces of the engine, with BenchmarkDotNet; its own options, such as --filter *Ancestry*");
            Console.WriteLine($"  {"compare",-12} compare <before> <after>: two result files, or two folders with them");
            Console.WriteLine($"  {"table",-12} table <folder or files>: the results of matrix as Markdown tables");
            return 0;
        }

        if (args[0] == "table")
        {
            return Table.Run(args[1..]);
        }

        if (args[0] == "compare")
        {
            return Compare.Run(args[1], args[2]);
        }

        if (args[0] == "micro")
        {
            BenchmarkDotNet.Running.BenchmarkSwitcher.FromAssembly(typeof(EngineMicro).Assembly).Run(args[1..]);
            return 0;
        }

        if (!scenarios.TryGetValue(args[0], out var scenario))
        {
            Console.Error.WriteLine($"There is no scenario '{args[0]}'. Without arguments you get the list.");
            return 1;
        }

        Probe.Install();
        var options = new Options(args[1..]);
        await scenario.Run(options, new Report(args[0].ToLowerInvariant(), options, string.Join(' ', args)));
        return 0;
    }
}
