# W3: the wait node

`builtin.wait` stops a run at a node until another system answers or a deadline passes. Branches beside it go on. It uses the
[store of W2](w2-wait-store.md).

**Not for use yet.** The node isn't in the list of built-in modules, so the designer doesn't offer it. It works only with clustering
until W5, nobody can answer from outside until W6, and a waiting run stays in memory until W4.

## What the author sets

```mermaid
flowchart LR
    A[Ask for approval] --> W{{"Wait for an answer<br/>deadline: 2d"}}
    A --> B[Something else]
    W -- received --> C[Load the data]
    W -- timedOut --> D[Send a reminder]
```

| Property | Meaning |
| --- | --- |
| `deadline` | A duration from now, such as `30m`, `12h` or `2d 6h`, or a time with its time zone, such as `2027-01-31T17:00:00+01:00`. Can be a template |
| `noDeadline` | Wait for as long as it takes |

One of them has to be set, and not both. A time without a time zone is refused, because the server's own would be a guess.

| Output | Fires | Carries |
| --- | --- | --- |
| `received` | when the answer came | the answer |
| `receivedAt` | with `received` | when it came |
| `timedOut` | when the deadline passed | when the wait was ended |

A passed deadline isn't an error: the node completes through `timedOut`. A branch that isn't taken is skipped, as after a condition.

**Top level only.** A wait inside a loop, a parallel branch, a try/catch, a transaction or an error handler path is refused when the
workflow is saved (`MA006`) and when a run is started, because the progress there isn't saved. `WaitPlacementChecker` works the bodies
out from the ports. If it misses one, the node fails when it is reached.

## How it works

```mermaid
sequenceDiagram
    participant N as NodeExecutor
    participant X as WorkflowExecutor
    participant S as IRunWaits (the store)
    N->>X: NodeWaitRequested (deadline)
    Note over N: its actor stops, nothing runs for the node
    X->>S: SettleAsync
    S-->>X: Open
    alt somebody answered
        X->>X: WaitAnswered, or its own look every 30 s
        X->>S: SettleAsync
        S-->>X: Answered, with the answer
        X->>X: complete the node through received
    else the deadline passed
        X->>S: SettleAsync (time out)
        S-->>X: TimedOut
        X->>X: complete the node through timedOut
    end
```

- **Only the store says how a wait ended.** The message about an answer, the timer and the regular look are just reasons to ask it. So a
  lost message only delays the run, and an answer and the deadline can't both win. If the answer was a moment faster than the
  deadline, the question "time out" gets the answer.
- **The first question is asked at once**, because the answer can be there already.
- **A long deadline isn't one long timer.** The executor looks at least every 30 seconds (`ExecutorLifecycleOptions.WaitPollInterval`).

```mermaid
stateDiagram-v2
    [*] --> Running: the node starts
    Running --> Waiting: NodeWaitRequested
    Waiting --> Completed: answer or deadline
    Waiting --> Failed: the answer can't be read
    Waiting --> Cancelled: the run is cancelled or fails
    Completed --> [*]
    Failed --> [*]
    Cancelled --> [*]
```

`NodeExecutionState.Waiting` is new. The run's own state stays `Running` until W4.

### Checkpoints

For a workflow that resumes on failover, a checkpoint lists the waiting nodes with their deadlines
([format 2](w1-checkpoint-upgrades.md)). A server that takes the run over goes on waiting: the wait node isn't run again, and a deadline
that passed in between ends the wait at once.

## When things fail

| Failure | What happens |
| --- | --- |
| The database is away | The run keeps waiting and asks again, after 1 second at first and at most every 30 |
| Another server owns the run by now | This one stops without writing anything |
| The answer isn't JSON, or can't be decrypted | The node fails; its error handling applies |
| The server has no store for waits | The node fails and names what is missing |
| The run is paused | The answer is taken, and the next nodes start when the run goes on |
| The server stops or dies | As for any running node: resumed if the workflow says so, otherwise `Failed`. W4 changes that for a run that only waits |

## What changed

| Area | Change |
| --- | --- |
| Modules | `ModuleResult.WithWait(WaitRequest)`: any module can make its node wait. `builtin.wait` does only that |
| Node states | `Waiting` |
| Validation | Error `MA006` |
| Configuration, database | None |

## Where to look

- [WaitModule.cs](../../../Workflow.Modules/Builtin/Flow/WaitModule.cs),
  [WaitPlacementChecker.cs](../../../Workflow.Modules/Validation/WaitPlacementChecker.cs)
- [WorkflowExecutor.Waits.cs](../../../Workflow.Engine/Actors/WorkflowExecutor.Waits.cs),
  [RunWaits.cs](../../../Workflow.Engine/Cluster/RunWaits.cs)
- Tests: [WaitNodeTests.cs](../../../Workflow.Tests/Engine/WaitNodeTests.cs) (the executor with the real store),
  [WaitModuleTests.cs](../../../Workflow.Tests/Modules/WaitModuleTests.cs) (settings and placement)
