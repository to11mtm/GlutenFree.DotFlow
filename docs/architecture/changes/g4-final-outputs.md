# G4: final outputs are saved with the run

A completed run's results are now written to its record, so they can be read after the run is over. Before,
the column existed but the engine never filled it, and `execute/sync` usually returned `outputs: null`.

It also changes one thing about G3: a value that the store refuses no longer keeps a run from starting or
ending.

## How it works

When a run completes, `WorkflowExecutor` takes the outputs of the end nodes (nodes with no successors).
`RunOutputs.ToStored` prepares them, and `EndExecutionAsync` writes them in the same statement as the end
state.

`RunOutputs.ToStored`:

1. turns each value into JSON, because the secret redactor cannot look into typed objects;
2. masks secrets per end node, before the node id is added, so that a port named like a secret variable is
   recognised;
3. names each value `{nodeId}.{port}`.

The executor of a finished run still answers status requests for a while, but it has no outputs. So the API
reads the record of a run that has just ended, and waits for it a short time.

```mermaid
sequenceDiagram
    participant C as Caller
    participant A as ActorWorkflowExecutionService
    participant X as WorkflowExecutor
    participant H as IExecutionHistoryRepository
    X->>X: CompleteWorkflow
    X->>H: EndExecutionAsync (Completed, outputs)
    C->>A: GET /executions/{id}
    A->>X: GetWorkflowStatus
    X-->>A: Completed, no outputs
    loop every 50 ms, up to 1 s (5 s for execute/sync)
        A->>H: GetExecutionAsync
    end
    alt the record has an end
        A-->>C: state, end time, error and outputs from the record
    else not in time
        A-->>C: the live status, outputsSaved false
    end
```

### Values the store refuses

A value can serialise fine and still be refused: Postgres does not take a null character in a text, and NATS
does not take a message over its limit. This looks like any other failed call, and retrying it would never
end. So from the third attempt on, a write that fails is repeated at once without the values. If the database
is away, that fails too, and the values are still there for the next attempt.

```mermaid
flowchart TD
    A[write with values] -->|ok| Z[done]
    A -->|fails, attempt 1 or 2| W[wait 1 s, then 2 s] --> A
    A -->|fails, attempt 3 or later| B[write without values]
    B -->|ok| D[done, warning logged]
    B -->|fails| E[wait, longer each time up to 30 s] --> A
```

It applies to both writes: Begin leaves out the inputs, End leaves out the outputs. Begin still gives up
after 1 minute, as in G3.

## What changed

### API

| Endpoint | Change |
| --- | --- |
| `GET /api/v1/executions/{id}` | `outputs` is filled for a completed run; new field `outputsSaved` |
| `GET /api/v1/executions/{id}/detail` | the same |
| `POST /api/v1/workflows/{id}/execute/sync` | returns the outputs; may wait up to 5 s more for the record |

| `state` | `outputs` | `outputsSaved` | Meaning |
| --- | --- | --- | --- |
| `Completed` | values | `true` | The results |
| `Completed` | `{}` | `true` | The run had no results |
| `Completed` | `null` | `false` | Not saved: a value could not be serialised or stored, the run is from before this change, or the record was not written within the wait |
| other | `null` | `false` | Failed, cancelled and unfinished runs have no outputs |

`outputsSaved` is not stored. It says whether the record has a map.

### Configuration

No new keys.

### Database

No migration. `executions.outputs` existed and is now written.

For custom persistence providers: `EndExecutionAsync` has a new optional parameter `outputs`, before the
cancellation token. `null` means there are none to show, an empty map that the run had no results.

### Behaviour that could surprise you

- Outputs are stored from now on. They take space, and anyone who may read the run can read them.
- Values of secret variables are shown as `••••••`. So are ports and JSON properties named like a secret
  variable. Masking follows the secret variables; data that is not declared secret is stored as it is.
- Stored outputs are JSON. A typed object comes back as a JSON object with camel-case names.
- A run whose inputs the store refuses now runs. Its record has no inputs.

## When things fail

| Failure | What happens |
| --- | --- |
| A value cannot be serialised | The run is `Completed` without outputs; a warning is logged |
| The store refuses the outputs | After about 3 seconds the end is written without them |
| Database away at the end | Retried with the outputs until it is back |
| The server dies before the end is written | As in G3: the run ends as `Failed` and has no outputs |

## Limits

- Only the end nodes' outputs are results. For other values, look at the node records.
- NATS saves outputs too. Its message size limit applies to the whole run record.

## Where to look

Source:

- [RunOutputs.cs](../../../Workflow.Engine/Actors/RunOutputs.cs)
- [WorkflowExecutor.RunRecord.cs](../../../Workflow.Engine/Actors/WorkflowExecutor.RunRecord.cs)
- [ActorWorkflowExecutionService.cs](../../../Workflow.Api/Execution/ActorWorkflowExecutionService.cs)
- [ExecutionContracts.cs](../../../Workflow.Api/Contracts/ExecutionContracts.cs)

Tests:

- [RunRecordTests.cs](../../../Workflow.Tests/Engine/RunRecordTests.cs)
- [RunStarterTests.cs](../../../Workflow.Tests/Api/RunStarterTests.cs)
- [ExecutionEndpointsTests.cs](../../../Workflow.Tests/Api/V1/ExecutionEndpointsTests.cs)
- [ExecutionRecordContract.cs](../../../Workflow.Tests/Persistence/ExecutionRecordContract.cs)

Design and notes on how the result differs: [plan 13, G4](../plans/13-run-groundwork.md).
