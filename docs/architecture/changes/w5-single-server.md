# W5: waiting runs on a single server

What [W4](w4-park-and-wake.md) does in a cluster now works on one server too: a run with nothing but waits left is stored and leaves
memory, and goes on after an answer or a deadline, also in the next process after a restart or a crash.

The wait node is in the module list from here on, so the designer offers it. **Nobody can answer from outside before W6**; until then only
the deadline ends a wait.

## How it works

In a cluster, the execution entity and the recovery singleton look after waiting runs. Without one, `WorkflowSupervisor` does
(`WorkflowSupervisor.Waits.cs`). The executor and the [store](w2-wait-store.md) are the same, and so is the code that takes or cancels a
parked run (`ParkedRuns`).

```mermaid
flowchart LR
    subgraph Cluster
        CE[ExecutionEntity] --> PR
        RC["RecoveryCoordinator<br/>scan every 5 s"] --> CE
    end
    subgraph Single["Single server"]
        SV["WorkflowSupervisor<br/>scan every 5 s"] --> PR
    end
    PR["ParkedRuns:<br/>take, put back, cancel"] --> ST[("IRunWaitStore")]
    CE --> EX[WorkflowExecutor]
    SV --> EX
    EX --> ST
```

- **A run gets an ownership row when it first waits.** The owner is `single:` and an id that is new for every process. A run without a wait
  has no row, and nothing changes for it.
- **The scan starts with the server.** So deadlines that passed while it was down end their waits within seconds of the start.

### While a run changes hands

A run is "undecided" while its executor is leaving after parking, and while it is being taken. Whatever comes for it then is kept and
looked at again afterwards: cancels, answers and questions about its status.

```mermaid
sequenceDiagram
    participant C as Clean-up at the start
    participant S as WorkflowSupervisor
    participant D as Store
    S->>D: take the run (its deadline has passed)
    Note over D: history says Running again
    C->>D: which runs are Running?
    C->>S: is this one running here?
    Note over S: undecided: no answer yet
    D-->>S: taken
    S->>S: start its executor
    S-->>C: yes
    Note over C: leaves it alone
```

Without this, the clean-up would take a run that is just being continued for one that a dead process left behind, and fail it.

## Fixed along the way (cluster)

If an entity was stopped while it was taking a run, both the entity and its background task handed the run back. When the same server
had taken the run again in between, the second hand-back took it away from its executor, and a step could run twice. Now exactly one of
the two hands it back (`PendingTake`). This goes for waking a parked run (W4) and for recovering a dead server's run (older).

## What changed

| Area | Change |
| --- | --- |
| Modules | `builtin.wait` is a built-in module |
| Run state | `Waiting` also without a cluster |
| Metrics | As in W4: a parked run isn't active, and going on isn't another start |
| Clean-up at the start | Leaves waiting runs alone, and removes ownership rows of runs that are over |
| Configuration, database | None |

## When things fail

| Failure | What happens |
| --- | --- |
| The server stops or is killed while a run waits | The next process continues it when its wait is over |
| The server is killed while a step runs, before or after a wait | The run is `Failed` at the next start, as without waits. "Resume on failover" needs a cluster |
| The server is killed just after it took the run | The next process continues it, [if no step could have begun](run-just-taken.md) |
| The checkpoint can't be read | The run fails with "could not go on after its wait" |
| History is in NATS, or there is no store | The node fails and says that it needs SQLite or Postgres |
| The database is `:memory:` | Waits work, but are lost with the process, like everything else |

**Data Protection keys:** checkpoints are encrypted with them, as in a cluster. If the keys are lost, waiting runs can't go on.

## Where to look

- [WorkflowSupervisor.Waits.cs](../../../Workflow.Engine/Actors/WorkflowSupervisor.Waits.cs),
  [LocalWaitServices.cs](../../../Workflow.Engine/Cluster/LocalWaitServices.cs),
  [ParkedRuns.cs](../../../Workflow.Engine/Cluster/ParkedRuns.cs)
- [SingleNodeRunCleanupService.cs](../../../Workflow.Api/Execution/SingleNodeRunCleanupService.cs)
- [SingleServerWaitTests.cs](../../../Workflow.Tests/Engine/SingleServerWaitTests.cs), and
  [ProcessKillTests.cs](../../../Workflow.Tests/Api/ProcessKillTests.cs) with a real server process that is killed
