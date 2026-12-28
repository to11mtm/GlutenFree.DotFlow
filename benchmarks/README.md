# Benchmarks

What we can measure about the speed and the growth of DotFlow, and how to do it again. The findings of the last full run are in the
[performance analysis](../docs/architecture/performance-analysis.md). This page is about the tool.

There are three types of benchmark:

| Type | Question | Where |
| --- | --- | --- |
| **Whole runs** | How long does a run take, how many fit into a second, what does it cost in memory and statements? | `Scenarios/RunScenarios.cs`, `ClusterScenarios.cs`, `ApiScenarios.cs` |
| **Store calls** | How long does one query take when the tables are full? | `Scenarios/StoreScenarios.cs` |
| **Small pieces** | What does one step of the engine cost by itself? Uses BenchmarkDotNet | `Micro/EngineMicro.cs` |

```mermaid
flowchart LR
    API["API host<br/>api"] --> SVC["Execution service<br/>shapes, concurrency, phases"]
    SVC --> SUP["Supervisor and executors<br/>shapes and logging without a store"]
    SUP --> CL["Cluster entities<br/>cluster, checkpoints, parked"]
    SUP --> ST["Stores<br/>due, history, variables"]
    CL --> ST
    SUP --> SM["Small pieces<br/>micro"]
```

## Run them

You need the .NET SDK, and Docker for everything with Postgres or SQL Server. The databases are new and empty each time, and are deleted afterwards.

```powershell
# The list of scenarios
dotnet run -c Release --project benchmarks/Workflow.Benchmarks

# One scenario
dotnet run -c Release --project benchmarks/Workflow.Benchmarks -- concurrency --store postgres --at-once 1,32 1>$null

# Compare the stores, and make tables of it: about 25 minutes
dotnet run -c Release --project benchmarks/Workflow.Benchmarks -- matrix --out benchmark-results/stores 1>$null
dotnet run -c Release --project benchmarks/Workflow.Benchmarks -- table benchmark-results/stores

# All of them: about 3 hours, estimated, since SQL Server and matrix came along
benchmarks/run-all.ps1 -Out benchmark-results/before

# Does the tool still work? Some minutes, and the numbers mean nothing
benchmarks/run-all.ps1 -Smoke
```

Results go to stderr, and as one JSON object per line to a file in `--out` (standard: `benchmark-results`, which git ignores). Stdout has only
what the engine logs. The first line of each file names the machine, the runtime and the commit.

## The scenarios

| Scenario | What it measures | Stores | Its own options |
| --- | --- | --- | --- |
| `shapes` | One run at a time: 1, 10 and 100 nodes in a row, 100 side by side, a loop over 1,000 items | all | `--shape`, `--runs`, `--rounds` |
| `concurrency` | 1, 8, 32 and 128 runs at once | all | `--at-once`, `--shape` |
| `matrix` | Every store with every shape and load, to compare the stores. See [below](#compare-the-stores) | all | `--store`, `--shape`, `--at-once`, `--passes`, `--seconds`, `--rounds`, `--workflows` |
| `sustained` | The same load for minutes, one result every 10 seconds. It shows what builds up, which short runs can't | all | `--seconds`, `--stay 60,0` (seconds that finished executors stay), `--at-once` |
| `payload` | An output of 1 KB, 100 KB and 5 MB handed through 10 nodes, and what it takes up in the database | none, sqlite, postgres, sqlserver | `--bytes` |
| `echo` | `builtin.passthrough` in a row. Each one should store the same amount; before pull request 23 the records doubled with every step | none, sqlite | `--nodes` (before the fix 16 is a lot) |
| `loop-limit` | Not about speed: does a loop with exactly `maxIterations` items finish, and does one more fail? Before pull request 23 the first failed too | none | |
| `wal` | Not about speed: is write-ahead logging accepted by a file and by the in-memory databases of the tests? | sqlite | |
| `logging` | The same runs with Akka's log level at OFF, ERROR and INFO. INFO is what the API host has | none | `--level` |
| `phases` | Where the time of one run goes, step by step. With Postgres and SQL Server also every statement and its mean time | sqlite, postgres, sqlserver | `--shape` |
| `growth` | What a finished run leaves behind: memory with and without the snapshot store, the grace period, the database | none, postgres, sqlserver | `--runs` |
| `cluster` | No cluster against 1 and 3 nodes. All of them are in one process | postgres, sqlserver | `--nodes`, `--at-once` |
| `checkpoints` | A workflow that resumes on failover against one that doesn't, with small and large values | postgres, sqlserver | `--runs` |
| `parked` | Parking and waking, memory of parked runs against waiting ones, and how fast the scan finds answers | postgres, sqlserver | `--parked`, `--in-memory` |
| `due` | The scans for due waits and orphans with 100, 10,000 and 100,000 parked runs | postgres, sqlserver, sqlite | `--parked` |
| `history` | Lists, details, clean-up queries and `/status` with 10,000 and 500,000 runs, with query plans | postgres | `--runs` |
| `variables` | Reading stored variables at the start of a run | postgres, sqlserver, sqlite | `--calls` |
| `writes` | Saving 1 and 10 variables, replacing one, taking a free lock and asking for a held one, by one caller and by many. `matrix` has none of this | postgres, sqlserver, sqlite | `--at-once`, `--passes`, `--seconds` |
| `api` | The whole API host on an in-memory transport: start, `execute/sync`, response sizes, and what an idle host does | sqlite, postgres, sqlserver | `--calls`, `--idle` |
| `micro` | BenchmarkDotNet: read a definition, validate, find ancestors, write a checkpoint, bind, evaluate, redact, one store call | sqlite, postgres | those of BenchmarkDotNet, such as `--filter *Ancestry*` |

Options for all whole-run scenarios: `--store none,sqlite,sqlite-wal,postgres,sqlserver`, `--log INFO`, `--grace 0` (seconds that a finished executor stays),
`--no-snapshots`, `--smoke`, `--out`.

`sqlserver` is SQL Server 2022 as it comes. The version can be in the name (`sqlserver-2019`, `sqlserver-2025`), and `-snapshot` at the end turns on
`READ_COMMITTED_SNAPSHOT`, which [we recommend](../docs/architecture/changes/sql-server.md#setting-it-up).

Some stores are experiments. They show what a change could bring, and the product doesn't do any of it:

| Store | What is different |
| --- | --- |
| `sqlite-wal` | Write-ahead logging |
| `sqlite-serial`, `sqlite-wal-serial` | The writes of the history go one at a time (in `TimedStores.cs`) |
| `sqlite-wal-serial-batch`, `postgres-batch` | Node records of all runs are saved together (in `NodeBatches.cs`) |
| `postgres-async` | Commits don't wait for the disk |

## What the numbers mean

| Number | Meaning |
| --- | --- |
| `runsPerSecond`, with `Min` and `Max` | The median, slowest and fastest round. A round lasts until everything about its runs is saved |
| `p50Ms`, `p95Ms`, `p99Ms` | From the start call to the announced end of a run |
| `startP50Ms` | How long the start call took |
| `savedP50Ms` | From the start call to the saved end |
| `allocatedKbPerRun`, `gen0` to `gen2`, `gcPauseMs` | Work for the garbage collector |
| `statementsPerRun` | Statements that linq2db sent. BEGIN and COMMIT are not counted |
| `connectionsPerRun` | Connections taken from the pool |
| `storeCalls` | Calls to each store method per run, and the mean time of one. Calls of one run overlap, so don't add them up |
| `deadlocks` | `matrix` with SQL Server: deadlocks that the server ended. Each is a call that ran again |
| `nodeRecordsLost` | Node records that could not be written. Only there if some were |

Before measuring, every scenario warms up. The engine is wired as in the API host, with the same registrations, a server garbage collector and
the 60 seconds that finished executors stay. One thing differs: Akka logs only errors. Use `--log INFO` for what the API host does.

## Results we keep

Full runs are in `benchmarks/results/<date>`, so a later one can be compared with them.

| Folder | What | Report |
| --- | --- | --- |
| [2026-12-27](results/2026-12-27) | All scenarios, after W5 (`d3da03b`, `a93c1a7`), Ryzen 9 7945HX | [Performance analysis](../docs/architecture/performance-analysis.md) |
| [2026-12-27-stores](results/2026-12-27-stores) | `matrix`: Postgres, SQL Server 2022 and 2025, SQLite (`19474b1`), same machine | Before linq2db made the SQL of SQL Server |
| [2026-12-28-linq2db](results/2026-12-28-linq2db) | `matrix` for Postgres, SQL Server 2022 and SQLite (`24e51e8`), and `writes` before and after, in a folder for each store and commit; same machine | [SQL Server](../docs/architecture/changes/sql-server.md#compared-with-the-other-stores), [linq2db](../docs/architecture/changes/linq2db-postgres-sqlite.md#how-fast-it-is) |

If a result is there more than once, `compare` takes the last one. Numbers from another machine can't be compared; repeat the old commit there.

## Compare the stores

`matrix` is for the question which store fits, or what a change does to all of them.

```mermaid
flowchart LR
    P["3 passes"] --> S["Each shape<br/>chain1, chain10, wide100"] --> D["Each store,<br/>new and empty"] --> L["Each load<br/>1, 8, 32, 128 at once"]
    L --> W["Warm up for 2 s,<br/>see how fast it is"] --> M["Measure about 6 s<br/>in 3 rounds"]
    M --> T["table: the median of the passes"]
```

- **By time, not by number.** A cell takes about 10 seconds whether a store does 5 runs in a second or 5,000. SQLite is the exception with many runs at
  once, because each round has at least twice as many runs as are under way.
- **The stores take turns** in each pass, so that a machine that gets slower meanwhile harms them all.
- `table` prints the median of the passes, and the slowest and fastest one if they are more than a tenth apart. Don't trust a difference within that.
- `--workflows 400` starts as many different workflows in turn. With one, all runs that start at the same time read the same workflow, which the shared
  reads make very cheap.
- Results of several calls can be in one folder; `table` puts them together. The same cell measured twice counts as another pass.

## Compare two versions

Run the same scenario on both commits, on the same machine, with nothing else going on:

```powershell
dotnet run -c Release --project benchmarks/Workflow.Benchmarks -- compare benchmark-results/before benchmark-results/after
```

It prints a Markdown table with the change of each number. Look at `runsPerSecondMin` and `Max` in the files first: a change smaller than that
spread is no change. Statements, allocations and sizes hardly vary, so trust those before times.

## What they can't tell

- Client, server, cluster nodes and database share one machine. There is no network, and they compete for the same processors.
- Commits on a laptop's SSD, through Docker's virtual disk, say little about a real database server.
- The modules do nothing. A real step that calls a service takes longer than all of the engine.

## Add one

1. Write a method `(Options, Report) => Task` in the file that fits, and use `Host` and `Measure`. Change no production code to make something
   measurable: decorate a store, as in `TimedStores.cs`.
2. Add it to the list in `Entry.cs`, to `run-all.ps1` and to the table above.
3. Give every number of runs a small value for `--smoke`, and try that first.
4. Keep the names of results stable: `compare` goes by them.
