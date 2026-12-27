# Fewer round trips to the database

Some store methods sent a query for each row. With a database on another machine, each of them costs the way there and back. They now send a fixed number.

| Call | Commands before | Now |
| --- | --- | --- |
| Read all variables of a scope, twice at the start of every run | 1, and 1 for each variable | 1 |
| Save the variables that a node sets, for each scope | 2 for each variable, and a commit | 3, and a commit |
| Take the notices that are due | 1, and 2 for each notice | 1 (SQLite: a look first, so that it takes the write lock only if there are some) |
| Purge a workflow | 12 with one run, 132 with 25 | 12 |
| End a run | 4, or 5 with a notice | 3, or 4 |
| Save node records | 1 for each | 1 for each batch |

[PostgresRoundTripTests](../../../Workflow.Tests.Integration/Persistence/PostgresRoundTripTests.cs) counts them.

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
- A batch has at most 100 records and 4 million characters. Postgres has 8 writers, SQLite 1.

Three things differ from Akka.Persistence.Sql:

| When | There | Here |
| --- | --- | --- |
| The queue is full (5,000) | The write is refused | The call waits. Otherwise history would be lost |
| A caller cancels | The whole batch is cancelled | Only that call |
| The database refuses a batch | All calls fail | Each record is saved by itself, so only the bad one fails |

A batch is only split up if the database refused it **before the commit**. After a commit without an answer the records may be there, and would be doubled.

## Also fixed

- **Searching workflows by tag.** Postgres filtered after paging, so pages were short or empty and the total counted all workflows. SQLite also found tags that only
  contain the text. Both now look for the whole tag, in the same case. In SQLite, a tag with a comma in it still counts as several.
- **Lists of runs** no longer load inputs and outputs, which the API never showed. `FindExecutionsAsync` gives `null` for both; `GetExecutionAsync` has them.

## What behaves differently

- If saving the variables of a node fails, none of that scope is saved. Before, those up to the failure were.
- Variables that are secret are still saved one by one.

There is no migration and no new setting. NATS works as before, except for the lists of runs.

## A trap: SQLite and texts over 255 characters

linq2db's `BulkCopy` with parameters cut off longer texts without an error, because the entities didn't say how long a text can be. Other statements never did.
The connection factory now says it for all of them. This was found before it was released, so no stored data is affected.

## Measured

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

- One run at a time is no faster on Postgres, and one with many nodes side by side is a little slower.
- With 4 writers, runs at 128 at once were saved after 309 to 373 ms. 16 were no better than 8.
- SQLite is still slow. [Write-ahead logging](../performance-analysis.md#recommendations) for all writes is the next step there.
