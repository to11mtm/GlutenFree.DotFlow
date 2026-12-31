# W2: the store for waiting runs

The database part of the [durable wait](../plans/14-durable-wait.md): it can put a run aside while it waits, keep the answer to a
wait, and hand the run to exactly one server when it can go on.

**Nothing uses it yet.** The wait node comes with W3, and runs are put aside from W4 on.

## How it works

A run that waits is *parked*: its ownership row has the owner `waiting`, which is no server's name, and its history record says
`Waiting`. The row holds the checkpoint to continue from. Waits and answers are in `run_waits`.

```mermaid
stateDiagram-v2
    state "Running, owned by a server" as Running
    state "Waiting, owner = waiting" as Waiting
    [*] --> Running
    Running --> Waiting: TryParkAsync
    Waiting --> Running: TryWakeAsync
    Running --> [*]: EndExecutionAsync
    Waiting --> [*]: EndExecutionAsync (cancel)
```

| `IRunWaitStore` | What it does | Results |
| --- | --- | --- |
| `TryParkAsync` | Saves the checkpoint, opens the waits, gives up the run | `Parked`; `WaitOver`: a wait has already ended, go on; `NotOwned`: the run has ended or moved |
| `SignalAsync` | Stores an answer. The run needn't have reached the wait | `Stored`, `StoredForParked`, `AlreadyAnswered`, `TimedOut`, `RunOver` |
| `SettleAsync` | Tells the run's server how a wait ended. With `timeOut`, a wait without an answer ends now | `Open`, `Answered`, `TimedOut`; `null` if the caller doesn't have the run |
| `TryWakeAsync` | Takes a parked run | `true` for one caller |
| `FindDueAsync` | Lists parked runs with an answer or a passed deadline, the longest overdue first | |

### No answer is lost

Every method is one transaction that locks the run's row in `executions` first. Ending a run locks the same row. So the two
moments that matter have a clear order:

```mermaid
sequenceDiagram
    participant X as Server that runs it
    participant D as Database
    participant S as Whoever answers
    alt the answer is first
        S->>D: SignalAsync
        D-->>S: Stored
        X->>D: TryParkAsync
        D-->>X: WaitOver, nothing was changed
        X->>D: SettleAsync
        D-->>X: Answered
    else parking is first
        X->>D: TryParkAsync
        D-->>X: Parked
        S->>D: SignalAsync
        D-->>S: StoredForParked
        Note over D: FindDueAsync lists the run
    end
```

An answer and a deadline can't both win either: `SignalAsync` and `SettleAsync` each write only if the other hasn't.

### Repeated calls

Every call can be repeated if its result got lost. `TryParkAsync` recognises its own checkpoint, `SettleAsync` gives the same outcome
again, and a repeated answer gets `AlreadyAnswered`. `TryWakeAsync` is different: a repeated
call gets `false`, because the run is no longer parked. If the call fails, the caller may own the run without knowing it, and has to
release it, as after a failed claim in recovery.

## What changed

| Area | Change |
| --- | --- |
| API | A workflow with a `Waiting` run can't be purged (`409`), as with other unfinished runs |
| Run states | `ExecutionState.Waiting` is new. Nothing sets it before W4 |
| Configuration | None |

### Database

SQLite migration 015, Postgres 014.

```mermaid
erDiagram
    executions ||--o| execution_ownership : "while unfinished"
    executions ||--o{ run_waits : has
    executions {
        id id PK
        text state "can be Waiting"
    }
    execution_ownership {
        id execution_id PK
        text owner "a server, released, or waiting"
        bytes checkpoint
    }
    run_waits {
        id execution_id PK
        text node_id PK
        bool open "the run is parked at this wait"
        time since
        time deadline "null: none"
        time answered_at
        bytes payload "the answer, encrypted by the caller"
        time timed_out_at
    }
```

- **Ending a run** deletes its waits, and its ownership row if it is parked. Purging a workflow does the same for its runs.
- **`IExecutionOwnershipStore.ListAsync` leaves parked runs out**, so recovery doesn't take them for orphans.

For custom persistence providers: `IPersistenceProvider.RunWaits` is `null` by default. A provider that returns a store must keep it in
one database with the history and the ownership rows, and `EndExecutionAsync` must clean up as described.

## Limits

- **SQLite and Postgres only.** NATS has no store for waits.
- The store doesn't encrypt answers. Whoever calls it must, as with checkpoints.
- A wait that is over keeps its row, with the answer, until the run ends.

## Where to look

- [IRunWaitStore.cs](../../../Workflow.Persistence/Abstractions/IRunWaitStore.cs)
- [SqliteRunWaitStore.cs](../../../Workflow.Persistence.Sqlite/Repositories/SqliteRunWaitStore.cs),
  [PostgresRunWaitStore.cs](../../../Workflow.Persistence.Postgres/Repositories/PostgresRunWaitStore.cs)
- [RunWaitStoreContract.cs](../../../Workflow.Tests/Persistence/RunWaitStoreContract.cs): the tests, run against SQLite (file and
  memory) and Postgres. The races are repeated 30 to 100 times
