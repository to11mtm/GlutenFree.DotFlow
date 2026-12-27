# Steady load: a run that ends no longer costs a search through all runs

After about a minute of steady load a server got slower and slower. With Postgres it lost two thirds of its throughput for a while, and
without a store it stopped almost completely. Two places looked at every run in memory each time one run ended:

| Where | What it looked through | Now |
| --- | --- | --- |
| `WorkflowSupervisor.HandleTerminated` | All executors, to find the one that stopped. Finished ones stay for 60 seconds, so there are up to 60 seconds' worth of runs | Finds it by its actor (`ActiveExecutors`) |
| `ExecutionEventBridge.Finish` | All cached workflow ids, to find the ones that have expired | Looks only at the ones it removes (`WorkflowIdCache`) |

Nothing else changes: finished executors still stay for 60 seconds, and the cache lets go of its runs at the same moments as before.

## How it works

```mermaid
flowchart TD
    subgraph Supervisor["WorkflowSupervisor: ActiveExecutors"]
        New["Run created, woken after a wait,<br/>or found again after a restart"] -->|Set| Both["by execution id → executor<br/>by executor → execution id"]
        Stop["Executor stopped<br/>(ended, cancelled or parked)"] -->|"TryRemove(actor)"| Both
        Both --> Id["Its execution id, without a search"]
    end
    subgraph Bridge["ExecutionEventBridge: WorkflowIdCache"]
        Event["Event of a run"] -->|"to the end"| Running["Running, oldest event first<br/>each stays 1 hour"]
        End["Run ended"] -->|"moves over, to the end"| Finished["Finished, oldest end first<br/>each stays 30 seconds"]
        End --> Sweep["Remove from the front of both,<br/>until one hasn't expired"]
    end
```

- **Only `ActiveExecutors` changes the two directions**, always both together.
- **An executor is found by its actor, not by its name.** A run that is continued after a wait gets a new executor with the same name. The end
  of the old one must not remove the new one.
- **The lists of the cache need no sorting.** All runs in a list stay equally long, and one that is used again moves to the end. A late event
  of a finished run doesn't keep it longer, as before.

## Measured

The `sustained` scenario of the benchmark (branch `analysis/performance`), runs of 10 nodes, on one laptop with nothing else going on. Both
versions are W6 (`0ba5904`), without and with this change.

```mermaid
xychart-beta
    title "Runs per second on Postgres, 32 at once: before (dips), after (level)"
    x-axis "seconds" [10, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120, 130]
    y-axis "runs per second" 0 --> 1600
    line [1151, 1437, 1434, 1437, 1464, 1393, 1438, 1377, 1112, 835, 625, 493, 1125]
    line [1207, 1460, 1511, 1462, 1463, 1449, 1450, 1401, 1392, 1440, 1428, 1449, 1463]
```

| | Before | After |
| --- | ---: | ---: |
| Postgres, 32 at once, slowest 10 seconds after the first minute | 493 runs/s | 1,392 runs/s |
| Postgres, p99 in the 10 seconds up to second 120 | 148 ms | 56 ms |
| No store, one at a time, seconds 100 to 130 | 0.1 to 0.2 runs/s | 3,738 to 3,992 runs/s |
| Live events, per finished run, 1,000 runs cached | 41 to 102 µs | 5 µs |
| Live events, per finished run, 36,000 runs cached | 234 to 319 µs | 5 µs |
| Live events, per finished run, 90,000 runs cached | 854 to 955 µs | 5 µs |

A second run on Postgres with this change, 190 seconds long, stayed between 1,388 and 1,547 runs a second after the first 10 seconds.

**The search was the whole reason for the dips on Postgres.** The analysis had left open whether the larger heap plays a part. It doesn't: the
heap is as large as before, 4 to 6 GB, and the dips are gone.

The live events were measured by themselves, with a hub that does nothing. `sustained` doesn't include them.

## What stays

Finished executors still take 27 KB each for 60 seconds, which is where the 4 GB come from. Letting them go earlier is its own step (number 12
in the analysis).

## Tests

| Test | What it holds |
| --- | --- |
| `SingleServerWaitTests.ARunThatLeftMemory_LeavesNothingBehind…` | Completed, cancelled, parked, woken, cancelled while parked, cancelled after waking: the supervisor remembers nothing of the run, and still finds another one |
| `SingleServerWaitTests.ASupervisorThatRestarts…` | It knows its executors again, and hears when they stop |
| `ActiveExecutorsTests` | Both directions stay in step, also with two executors of the same name |
| `WorkflowIdCacheTests` | The grace, the idle hour, and random sequences compared with a full search |

Each was seen to fail with a matching mistake in the code: one of the directions, the waits of a run or an expired id left behind, a restart
that forgets the executors.
