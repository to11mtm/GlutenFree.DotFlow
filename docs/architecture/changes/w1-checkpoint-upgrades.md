# W1: checkpoints that hold waits and survive upgrades

This is the first step of the [durable wait](../plans/14-durable-wait.md). A run that waits can wait longer
than a release lasts, so a server must read checkpoints written by an older one. The checkpoint can also
hold waiting nodes now.

**Nothing can wait yet.** There is no wait node and no `Waiting` state; W2 to W6 are not built. On a
running system every checkpoint is still format 1.

## How it works

A checkpoint starts with four bytes that name its format. `ExecutionCheckpointSerializer` reads every format
from 1 to `ExecutionCheckpoint.CurrentVersion` (now 2), and writes the oldest format that can hold the
checkpoint.

| Format | Body | Written when |
| --- | --- | --- |
| 1 | `ExecutionCheckpointWire` | `Waits` is empty; the same bytes as before |
| 2 | `ExecutionCheckpointWire2`: the format 1 body, `WaitNodes`, `WaitDeadlines` | `Waits` has entries |

```mermaid
flowchart TD
    subgraph Write
        A[ExecutionCheckpoint] --> B{Waits empty?}
        B -->|yes| C[format 1]
        B -->|no| D[format 2]
    end
    subgraph Read
        E[first four bytes] --> F{CanRead?}
        F -->|1| G[checkpoint, Waits empty]
        F -->|2| H[checkpoint with Waits]
        F -->|other| I[ExecutionCheckpointFormatException, IsOtherVersion]
    end
```

`ExecutionCheckpoint.Version` is the version of the object, not of the bytes. A checkpoint read from format 1
is converted and has version 2.

`ExecutionCheckpoint.Waits` maps a node id to its deadline, or `null` for none. Waiting nodes are not in
`StartedNodes`: a wait is not run again, it goes on.

### What recovery does with it

```mermaid
sequenceDiagram
    participant P as RecoveryPlanner
    participant C as ExecutionCheckpointSerializer
    participant X as WorkflowExecutor
    P->>C: Deserialize
    alt format not known
        C-->>P: ExecutionCheckpointFormatException
        P->>P: Fail, names the format number
    else read
        C-->>P: checkpoint
        P->>X: Resume
        X->>X: ValidateResume
        alt Waits not empty
            X->>X: refuse, the run fails
        else no waits
            X->>X: continue the run
        end
    end
```

A checkpoint with waits is refused and not ignored. Ignoring the waits would leave the nodes after them out
without a word.

## What changed

| Area | Change |
| --- | --- |
| API | None |
| Configuration | None |
| Database | No migration. The format is inside the stored checkpoint bytes |

Behaviour that differs:

- A run whose checkpoint has an unknown format fails with a message that says it was written by another
  version and gives the format number. Before, the message only said that the checkpoint could not be read.
- For developers: a change to the shape or meaning of a checkpoint means raising `CurrentVersion` and
  keeping the reader for every older format. A stored example of each format is a test.

## When things fail

| Failure | What happens |
| --- | --- |
| Corrupt or truncated bytes, or unequal wait arrays | `ExecutionCheckpointFormatException`; the run fails, as before |
| A format from a newer server | The run fails and the reason names the format |
| A checkpoint with waits on this version | The run fails; it cannot be continued yet |

## Rolling upgrades

A server from before W1 reads format 1 only. Since a checkpoint without waits is unchanged, older and newer
servers can continue each other's runs. Once waits exist, every server must be upgraded before a wait is
used.

## Limits

- Format numbers only go up. A server cannot read a format newer than itself.
- The rest of the durable wait is design only. Checkpoints are used with clustering, which needs a shared
  Postgres database; NATS cannot be used for it. See [clustering](../../clustering.md).

## Where to look

Source:

- [ExecutionCheckpointSerializer.cs](../../../Workflow.Engine/Serialization/ExecutionCheckpointSerializer.cs)
- [ExecutionCheckpoint.cs](../../../Workflow.Engine/Models/ExecutionCheckpoint.cs)
- [RecoveryPlanner.cs](../../../Workflow.Engine/Cluster/RecoveryPlanner.cs)
- [WorkflowExecutor.Checkpoints.cs](../../../Workflow.Engine/Actors/WorkflowExecutor.Checkpoints.cs)

Tests:

- [ExecutionCheckpointSerializerTests.cs](../../../Workflow.Tests/Engine/ExecutionCheckpointSerializerTests.cs)
- [RecoveryPlannerTests.cs](../../../Workflow.Tests/Engine/Cluster/RecoveryPlannerTests.cs)
- [ExecutorCheckpointTests.cs](../../../Workflow.Tests/Engine/ExecutorCheckpointTests.cs)

The design of all six steps: [plan 14](../plans/14-durable-wait.md).
