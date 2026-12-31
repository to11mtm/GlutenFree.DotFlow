# W4: waiting runs leave memory

When nothing but [waits](w3-wait-node.md) is left of a run, the run is put aside ("parked"): it is stored, no server has it, and it uses no
memory. An answer or a deadline continues it on exactly one server. It survives restarts and crashes of all servers.

**Only with clustering** so far. A single server follows with W5. The node isn't offered in the designer yet, and answers from outside
come with W6.

## How it works

```mermaid
sequenceDiagram
    participant X as WorkflowExecutor
    participant E as ExecutionEntity
    participant D as Store
    participant W as Whoever wakes it
    Note over X: only waits are left
    X->>D: TryParkAsync (checkpoint, open waits)
    D-->>X: Parked
    X->>E: ExecutionParked
    E->>X: StopParked
    Note over X,E: both are gone, the run is only rows
    W->>E: WaitAnswered or WakeExecution (a new entity)
    E->>D: TryWakeAsync
    D-->>E: true, for one server
    E->>X: start from the checkpoint
    X->>D: SettleAsync: how did the wait end?
    D-->>X: Answered or TimedOut
```

- **Parking is one transaction** in the [store](w2-wait-store.md). If an answer was faster, nothing is stored and the run goes on.
- **Two things wake a run.** Whoever stores an answer sends `WaitAnswered` for the run, through any server. And the recovery singleton looks
  every 5 seconds for parked runs with an answer or a passed deadline (`ExecutionPlacementOptions.WakeScanInterval`). The scan is what
  can be relied on; the message is only faster. So a deadline can be up to about 5 seconds late.
- **Waking can be asked for any number of times.** Only one call takes the run.
- **It doesn't matter whether the workflow resumes on failover.** No step was in flight. Going on isn't counted as a resume either.

A run isn't parked while a branch is still running, while it is paused, or if a deadline is less than 10 seconds away
(`ExecutorLifecycleOptions.ParkAhead`).

### Who has the run

```mermaid
stateDiagram-v2
    state "A server runs it" as Owned
    state "Parked: nobody has it" as Parked
    state "Released: recovery decides" as Released
    [*] --> Owned
    Owned --> Parked: only waits left
    Parked --> Owned: answer or deadline
    Owned --> Parked: a wake that went wrong
    Owned --> Released: the server stops
    Released --> Owned: recovery
    Owned --> [*]: the run ends
    Parked --> [*]: cancelled
```

Recovery never touches parked runs. The other direction matters too: a wake that fails before anything ran puts the run **back**, and doesn't
release it. Recovery fails a released run if its workflow doesn't resume on failover.

### Messages during the handover

Between "asked the store to park it" and its answer, the executor doesn't know whether the run is still its own. So it keeps cancels,
pauses and answers until it knows:

| The store says | What happens to them |
| --- | --- |
| Not parked | The executor handles them |
| Parked | Cancels and answers go to the entity, and from there to the next entity of this run |

`StopParked` is a message and not a stop, so that the executor first passes on what had already reached it.

## What changed

| Area | Change |
| --- | --- |
| Run state | `Waiting` in history, `GET /executions/{id}` and lists. API clients that know the states must expect it |
| Cancel | Works for a parked run: it ends at once, and live viewers are told |
| `execute/sync` | A run that waits isn't finished, so the call answers `202` after its timeout, as for any long run |
| Metrics | A parked run isn't active. When it goes on it is active again, and isn't counted as another start |
| Planned stop | Parked runs don't hold up a server that is shutting down |
| Purging a workflow | Locks its runs before their waits. In the other order, an answer at the same moment could deadlock on Postgres |
| Configuration, database | None |

For your own `IWorkflowMetrics`: there is a new method, `RecordContinued`.

## When things fail

| Failure | What happens |
| --- | --- |
| All servers stop while a run waits | Nothing. The next server that starts continues it when its wait is over |
| The server that ran it before dies | Nothing |
| The database is away while the run is being parked | It stays in memory, and parking is tried again until there is an answer |
| The answer of the store gets lost | Asked again; the same result |
| A server dies after it took the run | [If no step could have begun](run-just-taken.md), another server continues it. Otherwise as for any running run: resumed if the workflow says so, or `Failed` |
| A value can't be stored (for example an object of a script's own class) | The run fails at the wait, and the error names the value |
| The checkpoint can't be read (keys replaced, or a newer format) | The run fails with "could not go on after its wait" |

## Where to look

- [WorkflowExecutor.Waits.cs](../../../Workflow.Engine/Actors/WorkflowExecutor.Waits.cs): when to park, and what is held back
- [ExecutionEntity.cs](../../../Workflow.Engine/Cluster/ExecutionEntity.cs): leaving a parked run, waking, cancelling
- [RecoveryCoordinator.cs](../../../Workflow.Engine/Cluster/RecoveryCoordinator.cs): the scan;
  [RecoveryPlanner.cs](../../../Workflow.Engine/Cluster/RecoveryPlanner.cs): `DecideWake`
- [ParkedRunTests.cs](../../../Workflow.Tests/Engine/Cluster/ParkedRunTests.cs): real nodes and one database, with the critical moments held open
