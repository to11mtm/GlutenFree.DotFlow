# Performance analysis

Measured on 2026-12-27, up to and including [W5](changes/w5-single-server.md): commits `d3da03b` and `a93c1a7` on `analysis/performance`. The two differ only in the
benchmarks. The raw results are in [benchmarks/results/2026-12-27](../../benchmarks/results/2026-12-27), and [benchmarks/README.md](../../benchmarks/README.md)
says how to repeat them.

**Three findings are fixed since then**, on the W6 branch: the search in the supervisor and both bugs. They are marked below, and
[Fixed since](#fixed-since) has the new numbers. All other figures are the ones from W5.

"A run" below is a run of 10 nodes in a row that do nothing, unless another one is named.

## Summary

**What limits throughput**

- **SQLite: writers that collide.** The engine and its store do 6 to 9 runs a second, and the whole API host did 14. Each node record is its own transaction, they are all sent at once, and a
  writer that finds the file locked waits about 150 ms before it tries again. Write-ahead logging alone doesn't help. Together with one writer at a
  time it gives about 125 runs a second, and with node records saved together up to 250.
- **Postgres: the number of statements.** A server does about 1,300 runs a second. The database is busy with it, not the engine, and the disk isn't the limit.
- **After a minute of steady load the supervisor became the limit** ([fixed](changes/steady-load.md)). It searched all executors of the last 60 seconds each time one stopped. With Postgres,
  throughput halved again and again. Without a database it fell from 3,000 runs a second to less than one.

**What limits growth**

- **`builtin.passthrough` doubled its history with each step in a row** ([fixed](changes/loop-limit-and-passthrough.md)). 16 of them wrote 32 MB per run.
- **Values are stored about four times.** 100 KB through 10 nodes takes 4 MB per run, 5 MB takes 200 MB.
- **Nothing is ever cleaned up**, except by purging a whole workflow. That goes for runs, node records, variable versions, revisions, the audit log and delivered notices.
- Memory: 27 KB per run in its 60 seconds (4 GB at full speed), and 2 KB per run for good.

**What is fine**

- The engine by itself: 0.4 ms per run, and more than 15,000 runs a second.
- Parked runs. They cost next to no memory, and 100,000 of them make the scan no slower on Postgres.
- History queries with 500,000 runs: at most 55 ms.
- An idle server: about 50 small statements a minute.

**Two bugs, found on the way and [fixed since](changes/loop-limit-and-passthrough.md):** the doubling above, and a loop with exactly as many items as `maxIterations` failed after its last item.

## Fixed since

| Finding | At W5 | Now | More |
| --- | --- | --- | --- |
| Search for a stopped executor (#1) | Postgres, 32 at once, slowest 10 seconds after the first minute: 493 runs/s. No store, seconds 100 to 130: 0.1 to 0.2 runs/s | 1,392 runs/s. No store: 3,738 to 3,992 runs/s | [Steady load](changes/steady-load.md) |
| `builtin.passthrough` repeats everything (#2) | 16 in a row: 32 MB per run | 6 KB per run | [Loop limit and pass-through](changes/loop-limit-and-passthrough.md) |
| A loop with exactly `maxIterations` items fails (#2) | 10 items with a limit of 10 fail | They complete, 11 fail | [Loop limit and pass-through](changes/loop-limit-and-passthrough.md) |

- The "before" figures for the search were measured again, on W6 without the fix (`0ba5904`), so they differ a little from [Steady load](#steady-load) below.
- Pass-through and the loop limit were measured on `bc6c14a`, with the scenarios `echo` and `loop-limit`.
- The live event bridge had the same kind of search, which this analysis hadn't measured. It is fixed together with #1.
- The full set of scenarios hasn't been repeated.

## Where the time of a run goes

One run at a time, Postgres, from the start call until everything is saved: 13.5 ms. The engine's own part, measured without a store, is 0.4 ms of it.

```mermaid
pie showData title One run of 10 nodes on Postgres, in ms
    "Accept: record the run" : 0.9
    "Read the definition twice, hand over" : 2.4
    "Begin" : 1.5
    "Read variables, run the nodes" : 3.7
    "Wait for the last node records" : 0.9
    "End: 4 statements and a commit" : 4.0
```

The database needs less than 0.1 ms for each statement. The rest is the way there and back: an empty `SELECT 1` takes 0.42 ms here. Steps that wait
for one another therefore cost more than what they do.

```mermaid
sequenceDiagram
    participant C as Caller
    participant S as Supervisor
    participant X as Executor
    participant D as Store
    C->>D: definition, accept
    C->>S: start
    S->>D: definition again
    S-->>C: started (3.3 ms)
    X->>D: variables, begin
    X--)D: a record for each node, not waited for
    Note over X: end announced (8.6 ms)
    X->>D: end, once the records are saved
    Note over X,D: end saved (13.5 ms)
```

SQLite looks quite different. The same run, in ms:

| SQLite | Start call | Until the end is announced | Until it is saved | Sum |
| --- | ---: | ---: | ---: | ---: |
| As it is | 135 | 21 | 827 | 983 |
| With write-ahead logging | 184 | 5 | 715 | 904 |
| One writer at a time | 120 | 55 | 159 | 333 |
| Both | 6 | 2 | 7 | 15 |

The slow start call comes from the run before it, whose records are still being written.

## Measurements

Machine: Ryzen 9 7945HX (16 cores, 32 threads), 63 GB, NVMe, Windows 11, .NET 10.0.11 with the server garbage collector. Postgres 15 with standard settings
in Docker Desktop (16 processors, 16 GB). Six other containers were running and nearly idle. Akka logged errors only, unless stated.
Runs per second are the median of 3 to 5 rounds; the brackets show the slowest and the fastest.

### Runs per second

| Runs at once | No store | Postgres | SQLite | SQLite, WAL and one writer |
| ---: | ---: | ---: | ---: | ---: |
| 1 | 1,262 (1,116 to 2,039) | 160 (101 to 166) | 6.4 (5.8 to 7.3) | 124 (123 to 130) |
| 8 | 11,271 (10,325 to 12,519) | 865 (839 to 873) | 8.7 (7.4 to 9.2) | 124 (114 to 124) |
| 32 | 17,182 (9,645 to 19,220) | 1,274 (1,219 to 1,384) | 7.8 (7.1 to 8.9) | 128 (120 to 128) |
| 128 | 19,180 (15,651 to 21,908) | 1,369 (1,219 to 1,412) | not measured | not measured |

Time from the start call to the announced end on Postgres:

| Runs at once | p50 | p95 | p99 |
| ---: | ---: | ---: | ---: |
| 1 | 6 ms | 11 ms | 13 ms |
| 32 | 23 ms | 36 ms | 44 ms |
| 128 | 92 ms | 122 ms | 135 ms |

### Shapes, one run at a time

p50 until the announced end. For SQLite, records can still be on their way for seconds after that.

| Workflow | No store | Postgres | SQLite | Allocated per run, Postgres |
| --- | ---: | ---: | ---: | ---: |
| 1 node | 0.2 ms | 6.7 ms | 171 ms | 0.7 MB |
| 10 in a row | 0.4 ms | 5.8 ms | 31 ms, p95 565 ms | 1.2 MB |
| 100 in a row | 2.5 ms | 17 ms | 276 ms, p95 1.3 s | 11 MB |
| 100 side by side | 1.6 ms | 12 ms | not measured | 10 MB |
| Loop over 1,000 items | 37 ms | 97 ms | 1.7 s, p95 6.2 s | 72 MB |

The figures without a store are from a run with 3,000 warm-up runs. With 20 to 100 they were up to four times higher, because
the compiler hadn't finished. The first column of the table before has some of that too.

### Steady load

**Fixed since:** throughput now stays level with the 60 seconds too, see [the change](changes/steady-load.md). This is how it was at W5.

32 runs at once on Postgres, in steps of 10 seconds. This was measured twice, and the dips came at the same times.

```mermaid
xychart-beta
    title "Runs per second on Postgres: 60 s grace (dips), no grace (level)"
    x-axis "seconds" [10, 30, 50, 70, 90, 110, 120, 130, 150, 170, 190]
    y-axis "runs per second" 0 --> 1500
    line [1158, 1198, 1069, 1170, 1051, 765, 538, 1150, 1048, 795, 1128]
    line [1078, 1357, 1333, 1314, 1184, 1267, 1244, 1260, 1230, 1221, 1229]
```

| | Executors stay 60 s, as shipped | Executors stop at once |
| --- | ---: | ---: |
| Postgres, runs/s | 538 to 1,198 | 1,078 to 1,361 |
| Postgres, heap | up to 4.4 GB | below 1 GB |
| No store, one run at a time, seconds 100 to 120 | **0.4 to 17 runs/s**, one core busy | 3,000 to 3,100 runs/s |

`WorkflowSupervisor.HandleTerminated` went through all active executors to find the one that stopped. One search took 1 µs with 1,000 executors and
206 µs with 75,000. Without a database that explains the collapse: about 170,000 executors, 3,000 searches a second. On Postgres it accounted for a
quarter of a core at least. The fix has shown that it was the whole reason for the dips there too: the heap is as large as before, and the dips are gone.

### Statements per run

Counted. BEGIN and COMMIT are not included; N is the number of nodes.

| Setup | Statements | Runs/s, 32 at once |
| --- | --- | ---: |
| No cluster | N + 10 | 1,418 (1,360 to 1,464) |
| API host | N + 11, one of them for live events that may have no viewer | 1,217 |
| Cluster, 1 node | N + 17 | 1,102 (1,052 to 1,165) |
| Cluster, 3 nodes in one process | N + 17 | 1,052 (973 to 1,088) |
| Cluster, resumes on failover | 2N + 17 | see below |

- Three nodes in one process share one database and one machine, so this can't show whether a cluster scales.
- A stored variable adds one statement to every start. Reading 50 took 35 ms on Postgres; reading none took 0.9 ms.
- Under load one server used 103 database processes. That is all of Postgres' standard 100 connections: another client got "too many clients already".

### Workflows that resume on failover

A checkpoint with all outputs so far is saved after each node, and the next node waits for it. Postgres, one run at a time, p50 until the announced end:

| Workflow | Doesn't resume | Resumes | Checkpoints per run |
| --- | ---: | ---: | ---: |
| 10 nodes | 10 ms | 21 ms | 10 KB |
| 100 nodes | 16 ms | 118 ms | 356 KB |
| 100 KB x 10 nodes | 21 ms | 119 ms | 4.4 MB |
| 5 MB x 10 nodes | 23 ms | 5.3 s | 226 MB |

### Large values and `builtin.passthrough`

| One value through 10 nodes | Database per run | Runs/s, Postgres | Allocated per run |
| --- | ---: | ---: | ---: |
| 1 KB | 31 KB | 117 | 1.3 MB |
| 100 KB | 4.0 MB | 44 | 9 MB |
| 5 MB | 197 MB | 0.7 | 496 MB |

A node's inputs hold its predecessor's output three times: under the port, under `node.port`, and in the engine's own `__incomingBranches__`. The
output itself is stored once more. Without a store the value is only passed on by reference, and size makes no difference.

`builtin.passthrough` repeated all its inputs as outputs, `__incomingBranches__` included, so each step stored what came before it twice. That is
[fixed](changes/loop-limit-and-passthrough.md):

| Database per run, in a row | 4 | 8 | 12 | 16 |
| --- | ---: | ---: | ---: | ---: |
| At W5 | 8 KB | 127 KB | 2.0 MB | 32 MB |
| Now | 0.7 KB | 2.7 KB | 4.3 KB | 6.3 KB |

At W5 I didn't go further, to stay below 50 MB per run. At that rate 20 would have been 500 MB.

### Waiting runs

10,000 parked runs on Postgres. With one cluster node the figures are nearly the same.

| | No cluster | 1 cluster node |
| --- | ---: | ---: |
| Started and parked per second | 1,246 | 1,689 |
| Memory per parked run | 0.6 KB | 1.4 KB |
| Memory per run that waits in memory | 25 KB | 32 KB |
| From the answer to the end of the run, p50 / p99 | 10 / 13 ms | 10 / 12 ms |
| 1,000 answers that only the scan finds | 21 s | 24 s |

The memory of a parked run is mostly timers that go away after 30 seconds. The last row matters for deadlines: the scan takes at most 200 runs every
5 seconds. If 10,000 deadlines pass at the same moment, the last run goes on after more than 4 minutes.

| Scan, p50 | 100 parked | 10,000 | 100,000 |
| --- | ---: | ---: | ---: |
| Due waits, nothing due, Postgres / SQLite | 1.0 / 0.5 ms | 0.9 / 1.5 ms | 0.9 / 17 ms |
| Due waits, all due, Postgres / SQLite | 1.0 / 0.6 ms | 7 / 10 ms | 75 / 92 ms |
| Orphans, Postgres / SQLite | 0.7 / 0.1 ms | 1.3 / 2.8 ms | 8 / 32 ms |

### History

Postgres, p50:

| Query | 10,000 runs | 500,000 runs |
| --- | ---: | ---: |
| List, workflow with half of all runs, page 1 | 2.6 ms | 35 ms |
| The same, page 1,000 | 2.8 ms | 49 ms |
| List, workflow with one run in 20, page 1 | 2.3 ms | 55 ms |
| List by correlation id | 1.8 ms | 1.6 ms |
| One run / its node records | 0.8 / 0.8 ms | 0.8 / 0.6 ms |
| The count behind `/status` | 3.1 ms | 2.8 ms |

Nearly all of a list's time is the count; the page itself takes 0.1 ms. 500,000 runs with 3 small nodes each take 1 GB.

### API

- `execute/sync` takes 62 ms for a run of 1 node and for one of 10 nodes. `execute` answers in 2.5 to 3 ms. The rest is polling: it looks at once, after 50 ms, then after 100, 200 and 400 ms.
- 32 callers at once: 1,241 accepted a second, 1,217 finished.
- Idle for a minute with one completion endpoint: 51 statements, 1 ms of processor time per second.
- The node records of a loop over 200 items are 98 KB in one response. There is no paging.

## What was expected, and what came out

| Expectation | Result |
| --- | --- |
| The switched-off write-ahead logging makes SQLite slow | **Refuted as a single cause.** 4 runs/s with it, 6 to 8 without. Only together with one writer it helps |
| Commits wait for the disk | **Refuted for Postgres here.** With `synchronous_commit = off` 1,394 runs/s instead of 1,274 to 1,418 |
| One statement per node record is the main cost on Postgres | **Partly.** Saved together: 1,687 instead of 1,274 runs/s at 32 at once. No gain one at a time, and a single run of 100 nodes got slower (26 instead of 17 ms) |
| Akka's INFO log slows everything | **Mostly refuted.** About a quarter slower without a store, no clear difference with Postgres. The output was thrown away; a real console may be slower |
| Validation in the supervisor limits starts | **Refuted.** 4 µs for 10 nodes, 35 µs for 100 |
| The search for a stopped executor is costly | **Confirmed, and worse than expected.** Fixed since |
| Snapshots of finished runs pile up | **Confirmed, but small:** 2 KB per run, plus the run's final outputs |
| The ancestor cache never helps | **Confirmed, small:** 1.2 ms and 4 MB for 100 nodes, 0.01 ms for 10 |
| Lists are slow with a long history | **Mostly refuted:** 55 ms at 500,000 runs |
| Polling and scans cost something when idle | **Refuted** |
| linq2db's options per connection are costly | **Mostly refuted:** 0.2 ms and 30 KB for a read of one row, on top of 0.42 ms |
| `execute/sync` takes at least 50 ms | **Confirmed** |
| A loop with exactly `maxIterations` items fails | **Confirmed.** With a limit of 10: 9 items complete, 10 fail with "exceeded maxIterations limit". Fixed since |

**Why was write-ahead logging off?** (It is on [since](changes/sqlite-write-ahead-log.md).) `SqliteMigrationRunner.EnableWalModeAsync` begins with `return;`. It has been there since the file's first commit (`b09785f`,
2026-04-19), without a reason. The in-memory databases of the tests don't seem to be one: SQLite answers `memory` and changes nothing, also with a shared
cache and while somebody writes. One thing to watch: the check behind the `return;` only knows `:memory:`, not `Mode=Memory`.

## Recommendations

Ranked by gain against effort and risk. All of them keep the three promises: a run is recorded before it starts, a conditional write decides who
owns it, and no node of a resumable run starts before its checkpoint is saved.

| # | What | Evidence | Effort | Risk |
| --- | --- | --- | --- | --- |
| 1 | **Done** ([steady load](changes/steady-load.md)). **Supervisor: find a stopped executor directly**, by a second map or by its name, which contains the id | Halved throughput under steady load | Small | Low |
| 2 | **Done** ([loop limit and pass-through](changes/loop-limit-and-passthrough.md)). **Fix the two bugs.** `builtin.passthrough` shouldn't hand on the engine's own keys, and a loop should look for a next item before it checks its limit | 32 MB per run; failed loops | Small | Low. Somebody may read the repeated values |
| 3 | **Keep `__incomingBranches__` out of node records** and store each input once | 4 copies of each value | Small | Low. Old records stay as they are |
| 4 | **Done** ([write-ahead log](changes/sqlite-write-ahead-log.md)). **SQLite: write-ahead logging and one writer per process**, for all writes and not only the history | 6 to 9 → 125 runs/s | Medium | Medium. Two more files next to the database, which backups must include; not for network drives |
| 5 | **Loop and branch records: limit how many are under way, and log the lost ones** (`SubGraphExecutor.QueuePersistNode`) | A run can be saved as ended before they are; failures are silent | Small | Low |
| 6 | **Done** ([fewer round trips](changes/sql-round-trips.md)). **Save node records together** in one background writer. Whoever waits for a record still waits for its commit | Half the statements, a third more runs/s; SQLite 250 runs/s with #4 | Medium | Medium. Needs several writers on Postgres, and a small batch must not wait |
| 7 | **`execute/sync`: wait for the end event**, and poll only as a fallback | 62 ms for a run of 3 to 6 ms | Medium | Low. In a cluster the event comes from another node |
| 8 | **Checkpoints: save only what is new** since the last one | 100 nodes 118 instead of 16 ms; 5 MB 5.3 s | Large | High. New format, and resuming has to put the parts together. The save itself must stay before the node starts |
| 9 | **The scan for due waits: ask again at once after a full batch** | 40 runs a second at most | Small | Low |
| 10 | **Retention** for runs, node records, variable versions and delivered notices, off by default | Nothing is ever deleted | Medium | The owner has to decide what may go |
| 11 | **Drop the snapshot of a finished run**, once its record is saved | Nothing reads it | Small | Low |
| 12 | **Shorten the 60 seconds** of finished executors, once their record is saved | 27 KB per run, 4 GB at full speed | Small | Medium. Many tests rely on it. #1, which had to come first, is done |
| 13 | **Done** ([fewer round trips](changes/sql-round-trips.md)). **Read stored variables with one query** | 50 variables: 35 ms per start | Small | Low |
| 14 | **Cluster: skip two writes.** The end is written twice, and an ownership check protects only the in-memory snapshot | N + 17 statements | Small | Medium. The second end is a safety net; do it only if the first one failed |
| 15 | **State a pool size** per server in the settings and docs | All 100 connections used by one server | Small | Low |
| 16 | **An index on workflow and start time**, and no exact count for long lists | 35 to 55 ms at 500,000 runs | Small | Low. Not urgent |
| 17 | **Cache by workflow id and revision** what is derived from a definition | 1.2 ms and 4 MB for 100 nodes | Medium | Low. Not urgent |

#1, #2, #4, #6 and #13 are done. #3 is small and next.

## What a laptop can't tell

- **There is no network.** With a database 1 ms away, each step that waits for another costs that much more. The advice to save statements gets stronger.
- **Everything shares one processor**, the database included. Under load it used about 9 of the 16 processors that Docker has.
- **The disk is virtual.** That commits don't wait for it here says little about a database server.
- **The nodes do nothing.** One call to a real service takes longer than all of the engine.
- **Clusters weren't really tested.** Real nodes have their own machines, and their messages cross a network.
- `#4` and `#6` were tried in the benchmark, around the stores, and not built into the product. Take their figures as what is possible.
- Not measured: streaming regions, script compilation, LINQ, live events with many viewers, NATS, and memory over days.
