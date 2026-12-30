# A run that was just taken goes on after a crash

When a wait is over, a server takes the run and continues it. If the server was killed right then, the run ended as `Failed`, although none of
its steps had begun. The answer was used up: somebody had approved, and nothing happened. Now the run goes on.

## How it works

A step can only begin once the server has learned how the wait ended. That is one question to the store, `SettleAsync`. Until then the run is
marked as just taken.

```mermaid
stateDiagram-v2
    [*] --> Waiting: parked
    Waiting --> JustTaken: TryWakeAsync sets the mark
    JustTaken --> Going: SettleAsync says "over"<br/>and removes the mark, in one transaction
    Going --> [*]: steps run
    JustTaken --> Waiting: the server died.<br/>Nothing had begun
    Going --> Failed: the server died.<br/>A step may have begun
```

| The server dies | Single server, at the next start | Cluster |
| --- | --- | --- |
| Before it learned how the wait ended | The run waits again, and is taken at the next look | Another server continues it |
| After that | `Failed`, as before | `Failed`, or resumed with "resume on failover", as before |

**What stays:** if the server dies while a step runs, or while the last results are saved, the run still fails. Going on there could do a step
twice, so the workflow has to allow it (`resumeOnFailover`), and that needs a cluster.

**It isn't instant on a single server:** the next process first waits until the lock of the killed one has expired: up to 60 seconds (`RunCleanup:HostLeaseSeconds`).

## Measured

40 waiting runs are answered at the same moment, and the server is killed 100 to 700 ms later: 7 rounds each, SQLite with write-ahead log, one laptop,
2026-12-28. When a kill hits is chance, so what counts is what the failed runs had already done:

| Of 280 runs | Before | After |
| --- | ---: | ---: |
| Failed, and nothing was saved after the wait | 37 | 1 |
| Failed, and a step after the wait was saved | 1 | 21 |

The 21 had finished all their steps; only their end wasn't saved. The numbers leave out the few runs (2 before, 5 after) that hadn't gone on
or ended 20 seconds after the restart, because the lock hadn't expired yet.

## Why a mark of its own

- **Not the checkpoint:** a run that is executing its steps still has the checkpoint from when it was parked.
- **Not the history:** node records are saved after a step, so a missing one doesn't mean that no step ran.
- **Runs taken by an older version don't have the mark.** Nobody knows what they had begun, so they fail as before. In a rolling upgrade the mark is
  also removed whenever a run is parked or put back, because an older server wouldn't remove it.

## What changed

| Area | Change |
| --- | --- |
| Database | `execution_ownership.just_taken`: SQLite migration 17, Postgres 16, SQL Server 2 |
| Stores | `TryReturnAsync` only puts back a run that has the mark. `SettleAsync` has one more statement when a wait is over |
| Recovery | `RecoveryPlanner.Decide` continues a marked run also when its workflow doesn't resume on failover |
| Single server | `SingleNodeRunCleanupService` puts marked runs back instead of failing them |

For your own `IRunWaitStore` and `IExecutionOwnershipStore`: set, remove and return the mark as described there. Without it everything works as before.

## Where to look

- [IRunWaitStore.cs](../../../Workflow.Persistence/Abstractions/IRunWaitStore.cs), [RecoveryPlanner.cs](../../../Workflow.Engine/Cluster/RecoveryPlanner.cs),
  [SingleNodeRunCleanupService.cs](../../../Workflow.Api/Execution/SingleNodeRunCleanupService.cs)
- [RunWaitStoreContract.cs](../../../Workflow.Tests/Persistence/RunWaitStoreContract.cs): the mark, on every database
- [ParkedRunTests.cs](../../../Workflow.Tests/Engine/Cluster/ParkedRunTests.cs): a server of a cluster dies, before and after a step began
- [ProcessKillTests.cs](../../../Workflow.Tests/Api/ProcessKillTests.cs): the same with a real single server
