# G3: the run record comes first

A run is now put on record before the engine is asked to run it, and every record gets an end. Before, the
record was written after the start and best effort, so a run could execute without one, or stay `Running`
for ever after its process was killed.

This covers runs started through the execution API and through webhooks, when a persistence provider is
configured. Without a store there is nothing to record and nothing to clean up.

## How it works

The record moves through three conditional writes in `IExecutionHistoryRepository`.

| Step | Who | Call | When the condition does not hold |
| --- | --- | --- | --- |
| Accept | `RunStarter`, before it asks the supervisor | `AcceptExecutionAsync`: insert as `Pending`, without inputs | returns `false`: a run has this id |
| Begin | `WorkflowExecutor`, before any node | `BeginExecutionAsync`: `Pending` to `Running`, with inputs, revision and a begin token | returns `false`: another executor has the run, or it has ended |
| End | the executor, a clean-up, or a cancel | `EndExecutionAsync`: terminal state, end time, error | returns `Unchanged` or `Missing`: the first end stays |

A failed database call is not the same as a condition that did not hold. A failed call throws and is tried
again. A `false` or `Unchanged` is an answer.

```mermaid
sequenceDiagram
    participant C as Caller
    participant R as RunStarter
    participant H as IExecutionHistoryRepository
    participant S as WorkflowSupervisor
    participant X as WorkflowExecutor
    C->>R: start (API or webhook)
    R->>H: AcceptExecutionAsync (Pending)
    break the write fails
        R-->>C: refused, nothing runs (the API answers 503)
    end
    R->>S: CreateWorkflowInstance (with the execution id)
    S->>X: spawn and start
    S-->>R: WorkflowInstanceCreated
    R-->>C: execution id
    X->>H: BeginExecutionAsync (Running, begin token)
    alt false
        X->>X: StandDown, write nothing
    else true
        X->>X: StartInitialNodes
        X->>H: EndExecutionAsync (repeated until written)
    end
```

`BeginExecutionAsync` and the reply to `RunStarter` are not ordered. The caller can see the run as
`Pending` just after a start.

### The begin token

Each executor makes a `Guid` of its own and sends it with Begin. If the database wrote the Begin but the
answer was lost, the executor asks again with the same token and gets `true`. Without the token it would
take itself for a second executor and leave the run.

### States

```mermaid
stateDiagram-v2
    [*] --> Pending: accept
    Pending --> Running: begin
    Pending --> Failed: start refused, begin gave up, or never started
    Pending --> Cancelled: cancelled before begin
    Running --> Completed: end
    Running --> Failed: end, or left behind
    Running --> Cancelled: end
    Completed --> [*]
    Failed --> [*]
    Cancelled --> [*]
```

A run that nobody accepted (started past the API, straight at the engine) is inserted by Begin as
`Running`.

### Runs left behind

```mermaid
flowchart TD
    A[unfinished record] --> B{state}
    B -->|Pending for more than PendingLimitSeconds| C[Failed: accepted but never started]
    B -->|Running| D{clustering on?}
    D -->|yes| E[RecoveryCoordinator and ownership rows: resume or fail]
    D -->|no| F{holds lock single-node-host, and the supervisor does not know the run?}
    F -->|yes, and it started before the lock was taken| G[Failed: the process stopped]
    F -->|no| H[left alone]
```

- **With clustering**, `RecoveryCoordinator` looks for stale `Pending` runs once a minute. Runs that have
  an ownership row are recovered as before.
- **Without clustering**, `SingleNodeRunCleanupService` does both jobs. It acts only while it holds the
  lock `single-node-host`, and renews the lease every third of `HostLeaseSeconds`. It works in batches of
  200.

## What changed

### API

| Change | Detail |
| --- | --- |
| `503` on `execute` and `execute/sync` | The run could not be recorded, the engine did not answer within 15 seconds, or the node was draining for that long |
| `Pending` runs | Visible in history and status; can be cancelled |
| Refused starts | Now in the history as `Failed` runs with the reason (secret values hidden) |
| Webhook starts | Same path as the API. A failed launch is still answered with `500`, not `503` |

A repeated request after a `503` is a new run.

### Configuration

Section `RunCleanup`. The server does not start if a value is out of range.

| Key | Default | Minimum | Meaning |
| --- | --- | --- | --- |
| `RunCleanup:PendingLimitSeconds` | 300 | 1 | How long a run may stay `Pending` |
| `RunCleanup:HostLeaseSeconds` | 60 | 3 | Lease of `single-node-host`; used without clustering only |

The retry timing is in `ExecutorLifecycleOptions` and is not read from configuration: first retry after
1 second, doubling up to 30 seconds, and Begin gives up after 1 minute.

### Database

| Store | Migration | Change |
| --- | --- | --- |
| SQLite | 012 | `executions.begin_token TEXT NULL` |
| Postgres | 011 | `executions.begin_token UUID NULL` |

```mermaid
erDiagram
    executions {
        id id PK
        text state "Pending, Running, Completed, Failed, Cancelled"
        text error
        int workflow_revision
        uuid begin_token "new; which executor began the run"
    }
```

### Behaviour that could surprise you

- A run that cannot be recorded is not started. Before, it ran anyway.
- If the database fails at Begin, no node runs. The executor retries for up to a minute and then fails the
  run.
- After a restart of a server without clustering, its unfinished runs become `Failed`. This also applies to
  paused runs, because their record is still `Running`.
- A draining cluster node no longer moves a new run to another node under a new id. It answers
  `StartPostponed`, and `RunStarter` asks again every half second for up to 15 seconds.
  During a rolling update more starts can be refused than before. See
  [clustering](../../clustering.md).
- For custom persistence providers: `UpdateExecutionStatusAsync` is removed. Implement
  `AcceptExecutionAsync`, `BeginExecutionAsync`, `EndExecutionAsync` and `GetExecutionsInStateAsync`.

## When things fail

| Failure | What happens |
| --- | --- |
| Database away at the start request | `503`, nothing runs |
| Database away at Begin | Retried; after 1 minute the run fails without having run a node |
| Database away at the end | Retried until written. Without clustering the executor stays alive for it |
| Engine answers too late, run not begun | The record is ended as `Failed`; the caller gets `503` |
| Engine answers too late, run already begun | The caller gets the execution id |
| Process killed, no clustering | On the next start the run is `Failed`, after the old lease runs out (up to 60 seconds) |
| Two executors for one id | One gets `true` from Begin; the other starts no node |

## Limits

- **One database, one server, unless clustering is on.** A second process on the same database is not
  supported without clustering. The lock keeps it from failing the first one's runs, on SQLite and
  Postgres.
- **NATS** does the three writes with compare-and-set, so begin and end are safe. It has no database lock,
  so `single-node-host` is only held inside one process: a second server on the same NATS would fail the
  first one's runs. Finding runs by state reads every run, and the clean-up does that every 20 seconds with
  the defaults. NATS cannot be used with clustering.
- A run that was `Running` when its process died may have run some steps. Nothing is replayed without
  clustering.

## Where to look

Source:

- [RunStarter.cs](../../../Workflow.Api/Execution/RunStarter.cs)
- [WorkflowExecutor.RunRecord.cs](../../../Workflow.Engine/Actors/WorkflowExecutor.RunRecord.cs)
- [SingleNodeRunCleanupService.cs](../../../Workflow.Api/Execution/SingleNodeRunCleanupService.cs)
- [LeftBehindRuns.cs](../../../Workflow.Engine/Cluster/LeftBehindRuns.cs)
- [IExecutionHistoryRepository.cs](../../../Workflow.Persistence/Abstractions/IExecutionHistoryRepository.cs)

Tests:

- [RunStarterTests.cs](../../../Workflow.Tests/Api/RunStarterTests.cs)
- [RunRecordTests.cs](../../../Workflow.Tests/Engine/RunRecordTests.cs)
- [SingleNodeRunCleanupTests.cs](../../../Workflow.Tests/Api/SingleNodeRunCleanupTests.cs)
- [ProcessKillTests.cs](../../../Workflow.Tests/Api/ProcessKillTests.cs)
- [ExecutionRecordContract.cs](../../../Workflow.Tests/Persistence/ExecutionRecordContract.cs),
  run by [SqliteExecutionRecordTests.cs](../../../Workflow.Tests/Persistence/SqliteExecutionRecordTests.cs)
  and [ExecutionRecordStoreTests.cs](../../../Workflow.Tests.Integration/Persistence/ExecutionRecordStoreTests.cs)

Design and notes on how the result differs: [plan 13, G3](../plans/13-run-groundwork.md).
