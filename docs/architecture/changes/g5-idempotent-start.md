# G5: repeating a start is safe, and runs can be found again

A caller whose start request timed out could not know whether the workflow ran. With an `Idempotency-Key`
header, the same request sent again is the same run. A run can also keep the caller's own reference
(`correlationId`) and the person a system acted for (`onBehalfOf`).

## How it works

The key belongs to the caller. It is stored with the run at Accept, and the database allows one run per
caller and key. A repeated request is looked up before the workflow is, so it gets its run also when the
workflow has been changed or deleted since. Purging a workflow removes its runs, and their keys with them.

```mermaid
sequenceDiagram
    participant C as Caller
    participant A as ExecutionEndpoints
    participant S as ActorWorkflowExecutionService
    participant R as RunStarter
    participant H as IExecutionHistoryRepository
    C->>A: POST execute, Idempotency-Key
    A->>S: StartAsync (StartReference)
    S->>H: FindByRequestKeyAsync(caller, key)
    alt no run yet
        S->>R: StartAsync (RunRequest)
        R->>H: AcceptExecutionAsync
        alt false, an equal request was faster
            S->>H: FindByRequestKeyAsync
        else accepted
            R->>R: PlaceAsync
        end
    else other hash
        S-->>A: KeyReused
        A-->>C: 422
    else same hash, run is Pending
        S->>R: PlaceAsync (same id, accepted revision)
        A-->>C: 202, Idempotency-Replayed
    else same hash, run has begun or ended
        A-->>C: 202 with its id, Idempotency-Replayed
    end
```

### What counts as the same request

`StartReference` hashes what the caller wrote: the workflow id (or `name@version` for a start by name),
`revision`, `inputs`, the write mode, `correlationId` and `onBehalfOf`. The order of JSON properties does
not matter. The same workflow by id and by name are two different requests.

The hash is HMAC-SHA256 with a random 16-byte salt per run, because a request can contain secrets that are
easy to guess. The workflow definition is not part of it.

```mermaid
flowchart TD
    A[request with a key] --> B{store can keep keys?}
    B -->|no| C[400]
    B -->|yes| D{run for this caller and key?}
    D -->|no| E[start a new run]
    D -->|yes| F{same hash?}
    F -->|no| G[422]
    F -->|yes| H{Pending?}
    H -->|yes| I[ask the engine again with the same id]
    H -->|no| J[answer with the run]
```

### Asking the engine twice

A `Pending` run may have no executor: the server that accepted it can be gone. So it is asked for again.
This is safe. `WorkflowSupervisor` and the cluster's `ExecutionEntity` answer
`WorkflowInstanceCreated(AlreadyStarted: true)` for a run they have, where they used to refuse. Only one
executor can begin a run ([G3](g3-run-record.md)).

## What changed

### API

| Change | Detail |
| --- | --- |
| Request header `Idempotency-Key` | On `execute`, `execute/sync` and `execute/{name}` |
| Response header `Idempotency-Replayed: true` | The answer is an earlier run |
| Body field `correlationId` | The caller's reference, never interpreted |
| Body field `onBehalfOf` | Needs the role `Delegate` |
| `GET /api/v1/executions?correlationId=` | `workflowId` is now optional if `correlationId` is given |
| List items | New field `correlationId` |
| `GET /api/v1/executions/{id}/detail` | New fields `correlationId`, `onBehalfOf` |
| Webhook runs | `triggeredBy` is now `webhook:{id}`. Webhooks take no idempotency key |

The key, `correlationId` and `onBehalfOf` must each have 1 to 200 characters and no control characters.

| Status | When |
| --- | --- |
| `400` | A value is empty, too long or has a control character, or the store cannot keep keys |
| `403` | `onBehalfOf` without the role `Delegate` |
| `422` | The key was used by this caller for a different request |

**The `Delegate` role** is needed in addition to the right to start runs. Admins need it too: the role says
that the calling system signs people in itself. It gives the named person no rights, and `triggeredBy` stays
the calling system. With authentication off, the check passes.

**Who the caller is** for a key is the same id that becomes `triggeredBy`. With authentication off that can
be `X-Caller-Id`, or `system`.

The run's `correlationId` is not the audit log's. The audit log takes its own from the `X-Correlation-Id`
header.

### Configuration

No new keys.

### Database

| Store | Migration |
| --- | --- |
| SQLite | 013 |
| Postgres | 012 |

```mermaid
erDiagram
    executions {
        id id PK
        text request_caller "new"
        text request_key "new"
        text request_salt "new"
        text request_hash "new"
        text correlation_id "new, indexed"
        text on_behalf_of "new"
    }
```

`ux_executions_request` is unique on `(request_caller, request_key)` where a key is given.
`ix_executions_correlation` is a plain index on `correlation_id`.

For custom persistence providers: implement `SupportsRequestKeys`, `FindByRequestKeyAsync` and
`FindExecutionsAsync`. `GetExecutionsForWorkflowAsync` now calls `FindExecutionsAsync`.

### Behaviour that could surprise you

- A key stays with its run. A failed run is not started again by its key; use a new key.
- Keys do not expire.
- A repeated request is answered with the run even if it failed or was cancelled.

## When things fail

| Failure | What happens |
| --- | --- |
| The response was lost | Send the same request with the same key; you get the same run |
| The server died after Accept | The repeated request starts that run, as the revision it was accepted with |
| `503`: the run could not be recorded | Nothing was stored; repeating with the key starts it |
| `503`: the node was draining | The run is `Pending`; repeating with the key continues it |
| `503`: the engine did not answer within 15 seconds | The run is recorded as `Failed` unless it had begun. Repeating with the key returns that run and starts nothing; use a new key |
| Nobody repeats | The `Pending` run becomes `Failed` as never started ([G3](g3-run-record.md)) |
| Many equal requests at once | One run |

## Limits

- **NATS** cannot keep a second value unique, so it takes no request with a key (`400`). `correlationId` and
  `onBehalfOf` work, and the search by `correlationId` reads every run.
- A request without a key is always a new run.

## Where to look

Source:

- [ExecutionEndpoints.cs](../../../Workflow.Api/V1/ExecutionEndpoints.cs)
- [StartReference.cs](../../../Workflow.Api/Execution/StartReference.cs)
- [ActorWorkflowExecutionService.cs](../../../Workflow.Api/Execution/ActorWorkflowExecutionService.cs)
- [RunStarter.cs](../../../Workflow.Api/Execution/RunStarter.cs)
- [RunRequest.cs](../../../Workflow.Persistence/Models/RunRequest.cs)

Tests:

- [IdempotentStartTests.cs](../../../Workflow.Tests/Api/V1/IdempotentStartTests.cs)
- [AuthTests.cs](../../../Workflow.Tests/Api/Auth/AuthTests.cs)
- [WorkflowSupervisorTests.cs](../../../Workflow.Tests/Engine/WorkflowSupervisorTests.cs)
- [ExecutionPlacementTests.cs](../../../Workflow.Tests/Engine/Cluster/ExecutionPlacementTests.cs)
- [ExecutionRecordContract.cs](../../../Workflow.Tests/Persistence/ExecutionRecordContract.cs)

For callers: [Repeating a start safely](../../rest-api.md#repeating-a-start-safely). Design and notes on how
the result differs: [plan 13, G5](../plans/13-run-groundwork.md).
