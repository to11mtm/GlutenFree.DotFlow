# Fewer round trips to the database

Some store methods of SQLite and Postgres sent a query for each row. With a database on another machine, each of them costs the way there and back. They now send a fixed number. The SQL Server stores came later and never did it otherwise.

| Call | Commands before | Now |
| --- | --- | --- |
| Read all variables of a scope, twice at the start of every run | 1, and 1 for each variable | 1, or a part of one (Postgres, SQL Server) |
| Read a workflow, twice at the start of every run | 1 | 1, or a part of one (Postgres, SQL Server) |
| Save the variables that a node sets, for each scope | 2 for each variable, and a commit | 3, and a commit. In Postgres [1 since then](linq2db-postgres-sqlite.md#variables-in-postgres) |
| Take the notices that are due | 1, and 2 for each notice | 1 (SQLite: a look first, so that it takes the write lock only if there are some) |
| Purge a workflow | 12 with one run, 132 with 25 | 12 |
| End a run | 4, or 5 with a notice | 3, or 4 |
| Save node records | 1 for each | 1 for each batch |

[PostgresRoundTripTests](../../../Workflow.Tests.Integration/Persistence/PostgresRoundTripTests.cs) and
[SqlServerRoundTripTests](../../../Workflow.Tests.Integration/Persistence/SqlServerRoundTripTests.cs) count them.

## Node records are saved together

[WriteQueue](../../../Workflow.Persistence/WriteQueue.cs) follows the write queue of the journal in Akka.Persistence.Sql.

```mermaid
flowchart LR
    A[Node ends] --> Q[Queue]
    B[Node ends] --> Q
    C[Node ends] --> Q
    Q --> W1[Writer] --> D[(Database)]
    Q --> W2[Writer] --> D
    W1 -. "saved" .-> A
```

- **A call still returns when its record is saved**, so the end of a run waits for its node records as before.
- **Nothing waits for company.** A free writer takes what is there. Records gather only while all writers are busy.
- A batch has at most 100 records and 4 million characters. Postgres has 8 writers, SQL Server 4, SQLite 1. On SQL Server, 8 were no better than 4, and 2 fell behind.

Three things differ from Akka.Persistence.Sql:

| When | There | Here |
| --- | --- | --- |
| The queue is full (5,000) | The write is refused | The call waits. Otherwise history would be lost |
| A caller cancels | The whole batch is cancelled | Only that call |
| The database refuses a batch | All calls fail | Each record is saved by itself, so only the bad one fails |

A batch is only split up if the database refused it **before the commit**. After a commit without an answer the records may be there, and would be doubled.

## Reads at the same time share a query (Postgres, SQL Server)

Every start of a run reads its workflow twice, the global variables and those of its workflow. With hundreds of runs at once, those are hundreds of
small queries. [ReadQueue](../../../Workflow.Persistence/ReadQueue.cs) puts up to 25 of them into one, or 10 on SQL Server. The idea is from
[a draft for Akka.Persistence.Sql](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/434) that does it for snapshots.

```mermaid
sequenceDiagram
    participant A as Run 1
    participant B as Runs 2 to 9
    participant Q as Queue
    participant D as Postgres
    A->>Q: workflow a
    Q->>D: a
    B->>Q: workflows a, b, c
    Note over Q: all readers are busy: these wait
    D-->>Q: a
    Q-->>A: a
    Q->>D: a, b, c in one query
    D-->>Q: a, b, c
    Q-->>B: each its own
```

- **It isn't a cache.** A call only joins a query that hasn't started yet, so it sees whatever was saved before it. That is why workflow `a` is read again above.
- **Nothing waits for company.** With few runs, each read is a query of its own, as before. On Postgres there are 4 readers for workflows, 4 for variables and
  4 for runs that are only looked at; on SQL Server 8 for each.
- Every call gets an answer, also for an id that doesn't exist. A workflow that can't be read fails only those who asked for it.
- In a cluster, each server has its own queue.
- SQLite doesn't have it. It is in the same process, so there is no way to save.

It fits reads by id that many do at the same time. It doesn't fit lists, or reads in a transaction: those must see what their own transaction wrote.

### On SQL Server a shared query must not wait

In Postgres a read never waits for a write. In SQL Server it does, unless `READ_COMMITTED_SNAPSHOT` is on. A few rows that are being saved would then stop all readers,
and with them everybody else. So [SharedReads](../../../Workflow.Persistence.SqlServer/Data/SharedReads.cs) puts a rule around the queue:

```mermaid
flowchart LR
    Q[Queue] --> S["One query for up to 10 ids,<br/>which waits for no lock"]
    S -->|no lock in the way| A[Everybody has an answer]
    S -->|a row is locked| E["Each id by itself,<br/>outside the queue"]
    E --> F[Free rows: answered at once]
    E --> L[Locked row: only its callers wait]
    S -. "the reader is free again" .-> Q
```

With the setting on, no lock is ever in the way, so it is the same code. A shared query also looks rows up by their key instead of scanning, and gets the ids as one
parameter. Why, and what was measured: [SQL Server](sql-server.md#reading-together).

## Runs without their values

A run's inputs and outputs, and those of each node, can be megabytes. Many who read a run only want to know how it stands. There are now two ways to read:

| | With inputs and outputs | Without |
| --- | --- | --- |
| A run | `GetExecutionAsync` | `GetExecutionSummaryAsync`, or `GetExecutionSummariesAsync` for several with one query |
| Its nodes | `GetNodeExecutionsAsync` | `GetNodeStatesAsync` |
| Lists of runs | | `FindExecutionsAsync`, `GetExecutionsInStateAsync` |

| Who | Reads |
| --- | --- |
| The details of a run and of its nodes, recovery, continuing a parked run | Everything, as before |
| The status of a run that is over | The whole run, because the status has its outputs, but only the states of its nodes |
| Cancelling | The run without values, and no nodes. It read all of them before |
| Live views, and the check whether a run is still pending | The run without values. On Postgres and SQL Server, those that ask at the same time share a query |
| Clean-up: spilled data, rows and runs that a stopped process left behind | The runs without values, many with one query |

- **`null` means nothing in a summary.** Whoever wants to know whether a run has outputs needs the whole record.
- If one of the runs that the clean-up of spilled data reads together can't be read, it reads them one by one, and keeps only what belongs to the bad one.
- A store that doesn't implement the new methods still works: they fall back to the whole record. NATS does that.

## Also fixed

- **Searching workflows by tag.** Postgres filtered after paging, so pages were short or empty and the total counted all workflows. SQLite also found tags that only
  contain the text. Both now look for the whole tag, in the same case. In SQLite, a tag with a comma in it still counts as several.
- **Lists of runs**, also those that the clean-up uses, no longer load inputs and outputs, which the API never showed. `FindExecutionsAsync` gives `null` for both; `GetExecutionAsync` has them.

## What behaves differently

- If saving the variables of a node fails, none of that scope is saved. Before, those up to the failure were.
- Variables that are secret are still saved one by one.

There is no migration and no new setting. NATS works as before, except for the lists of runs.

## A trap: SQLite and texts over 255 characters

linq2db's `BulkCopy` with parameters cut off longer texts without an error, because the entities didn't say how long a text can be. Other statements never did.
The connection factory now says it for all of them. This was found before it was released, so no stored data is affected.

## Measured

These are Postgres and SQLite. SQL Server is on [its page](sql-server.md#compared-with-the-other-stores), side by side with them.

Runs of 10 nodes that do nothing, before and after, in turn on the same laptop on 2026-12-27. The database is local, so there is no network. Other work was going on
at times, so compare within a row only.

| | Before | After |
| --- | ---: | ---: |
| Postgres, 128 at once, runs/s | 1,046 to 1,075 | 1,565 to 1,579 |
| The same, until a run is saved, p50 | 175 to 182 ms | 138 to 145 ms |
| Postgres, 128 at once for 40 seconds, runs/s | 1,054 to 1,350 | 1,521 to 2,240 |
| Postgres, statements per run, 128 at once | 20 | 9.2 |
| SQLite, 1 at once, runs/s | 4 | 13 |
| SQLite, 8 at once, runs/s | 7 | 21 |
| Postgres, one run with 100 nodes side by side, p50 | **13 ms** | **17 ms** |
| Postgres, one run with 100 nodes in a row, p50 | 30 ms | 29 ms |

The shared reads by themselves, against the version just before them. 10 variables in each scope, 256 runs at once:

| | Before | After |
| --- | ---: | ---: |
| One workflow, runs/s | 1,512 to 1,520 | 2,184 to 2,209 |
| 400 workflows, runs/s | 2,003 to 2,085 | 2,165 to 2,656 |
| 400 workflows, statements per run | 9.1 | 5.8 |
| 400 workflows, 3 servers in one process, statements per run | 15.1 | 12.2 |
| The same, runs/s | 1,355 to 1,357 | 1,321 to 1,524 |
| 400 workflows, **one run at a time**, p50 | 6.9 to 7.1 ms | 7.2 to 7.7 ms |

Runs without their values, for a run of 200 nodes with 10 KB of inputs and 10 KB of outputs each, and for 300 runs with as much. Calls to the store only:

| | Before | After |
| --- | ---: | ---: |
| Status of the run | 44 ms, 16 MB allocated | 2.7 ms, 0.2 MB |
| Clean-up looks at the 300 runs | 306 ms, 33 MB | 2.2 ms, 0.3 MB |

- For a cluster this shows fewer statements, but not more speed: all three servers shared one machine with the database.
- One run at a time is no faster on Postgres, and the shared reads add about 0.3 ms to it. One run with many nodes side by side is a little slower too (first table).
- With 4 writers, runs at 128 at once were saved after 309 to 373 ms. 16 were no better than 8.
- SQLite is still slow. [Write-ahead logging](../performance-analysis.md#recommendations) for all writes is the next step there.
