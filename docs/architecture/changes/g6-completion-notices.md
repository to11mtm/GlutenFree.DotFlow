# G6: a configured endpoint is told when a run ends

A caller no longer has to poll for a run's state. A start request can name a configured endpoint, and
DotFlow posts a signed notice to it when the run ends, in whatever way it ends.

## How it works

The notice is written to `completion_notices` in the same transaction as the run's end, inside
`EndExecutionAsync`. So it exists if and only if the end does, whoever ends the run: the executor, a cancel,
a refused start or a clean-up. The message is fixed at that moment, and every attempt sends the same text.

`CompletionNoticeSender` runs on every node. It serves each endpoint on its own, so one that does not answer
does not hold up another.

```mermaid
sequenceDiagram
    participant X as WorkflowExecutor
    participant H as IExecutionHistoryRepository
    participant N as ICompletionNotices
    participant S as CompletionNoticeSender
    participant E as Endpoint
    X->>H: EndExecutionAsync
    Note over H: end and notice in one transaction
    loop every 2 s per endpoint
        S->>N: TakeDueAsync (lease 60 s, up to 20)
    end
    S->>E: POST notice, signed
    alt 2xx within 10 s
        E-->>S: ok
        S->>N: MarkDeliveredAsync
    else anything else
        S->>N: MarkFailedAsync (next attempt, or give up)
    end
```

Delivery is **at least once**. A sender that dies, or cannot write the result, does not report; the lease
runs out and the notice is sent again with the same id.

```mermaid
stateDiagram-v2
    [*] --> Waiting: run ended
    Waiting --> Waiting: failed attempt, or lease ran out
    Waiting --> Delivered: 2xx
    Waiting --> GivenUp: next attempt would be past 7 days
    GivenUp --> Waiting: admin retry
    Delivered --> [*]
```

The wait after a failed attempt is 5 seconds, then twice as long each time, up to an hour.

### The message

```json
{
  "noticeId": "…", "executionId": "…", "workflowId": "…", "workflowRevision": 3,
  "state": "Completed", "correlationId": "order-4711",
  "startedAt": "…", "completedAt": "…", "error": null, "outputsSaved": true
}
```

It has no outputs. The receiver reads them with `GET /api/v1/executions/{id}/detail` and its own rights.

| Header | Content |
| --- | --- |
| `X-DotFlow-Notice-Id` | The notice's id |
| `X-DotFlow-Timestamp` | When this attempt was made, in Unix seconds |
| `X-DotFlow-Signature` | `v1=` and the lower-case hexadecimal HMAC-SHA256 of timestamp, `.` and body, with the endpoint's secret as key |

A receiver must check the signature over the body as received, refuse old timestamps, and expect a notice
more than once.

### The end waits for node records

So that whoever is told of the end finds the node records, the executor waits for those still being written,
for at most 2 seconds. Records of nodes inside loop, branch and parallel bodies are written by another actor
and can still arrive a moment later.

## What changed

### API

| Change | Detail |
| --- | --- |
| Body field `callback` | The name of an endpoint; case does not matter. An address is not accepted |
| `GET /api/v1/executions/{id}/detail` | New field `callback` |
| `GET /api/v1/completion-notices?state=&endpoint=&page=&pageSize=` | Admin. Newest first. `state`: `Waiting`, `Delivered`, `GivenUp` |
| `POST /api/v1/completion-notices/{id}/retry` | Admin. Due now, attempts start anew. `202`; `409` if delivered; `404` if unknown |
| `GET /status` | New field `completionNotices` with `waiting` and `givenUp` |

A `callback` that is not configured, or a store that keeps no notices, gets `400`. The `callback` is part of
what an [idempotency key](g5-idempotent-start.md) stands for. Webhooks cannot name one.

### Configuration

```json
"Completion": {
  "Endpoints": {
    "orders": { "Url": "https://orders.internal/dotflow/completed", "Secret": "at least 16 characters" }
  }
}
```

| Key | Rule |
| --- | --- |
| `Completion:Endpoints:{name}:Url` | Absolute `http` or `https` address |
| `Completion:Endpoints:{name}:Secret` | At least 16 characters; can be `Completion__Endpoints__{name}__Secret` |

There are no endpoints by default. With a persistence provider, a wrong setting keeps the server from
starting. The sender follows no redirects, sends no cookies and does not log requests, because an address can
contain a secret.

### Database

| Store | Migration |
| --- | --- |
| SQLite | 014 |
| Postgres | 013 |

```mermaid
erDiagram
    executions ||--o| completion_notices : "at most one"
    executions {
        id id PK
        text callback_endpoint "new"
    }
    completion_notices {
        id id PK
        id execution_id UK
        text endpoint
        text payload
        text state
        time created_at
        time since "creation or last admin retry"
        int attempts
        time next_attempt_at
        text last_error
        time delivered_at
        id lease "attempt under way"
    }
```

For custom persistence providers: `IPersistenceProvider.CompletionNotices` is `null` by default. A provider
that returns one must write the notice in the transaction of the end.

### Behaviour that could surprise you

- A refused start ends a run, so it sends a notice too, although the caller already got an error.
- Purging a workflow removes its delivered and given-up notices. Waiting ones are kept and still sent.
- The end of a run can now be written up to 2 seconds later.

## When things fail

| Failure | What happens |
| --- | --- |
| The notice cannot be written | The run's end is not written either; the end is retried |
| Receiver down or answers other than 2xx | Retried, less and less often, for 7 days, then `GivenUp` and an error in the log |
| A node dies while sending | Sent again after the lease (60 seconds) |
| An endpoint is removed from the configuration | Its notices stay `Waiting` until it is back |
| A request is repeated with a `callback` that has since been removed | `400`, not the earlier run |

## Fixed along the way

- **A start with an idempotency key that the engine didn't answer in time** stays `Pending`, so the repeated request continues it.
  With [G5](g5-idempotent-start.md) alone it ends as `Failed`, and its key can't start it any more.
- **A start during a rolling restart** could wait 15 seconds and get `503`, because the message that places the run can get lost while
  a server leaves the cluster. `RunStarter` now asks again after 4 seconds, under the same id.
- **An error text with a null character** no longer keeps Postgres from recording the end of a run. The character is replaced.

## Limits

- **NATS** keeps no notices. A start with a `callback` gets `400`.
- Do not rely on the notice alone: ask about runs that stay quiet for too long.
- With authentication off, `GET /status` shows the counts to anyone.

## Where to look

Source:

- [CompletionNoticeSender.cs](../../../Workflow.Api/Execution/CompletionNoticeSender.cs)
- [CompletionOptions.cs](../../../Workflow.Api/Execution/CompletionOptions.cs)
- [CompletionNoticeEndpoints.cs](../../../Workflow.Api/V1/CompletionNoticeEndpoints.cs)
- [CompletionNotice.cs](../../../Workflow.Persistence/Models/CompletionNotice.cs)
- [SqliteCompletionNotices.cs](../../../Workflow.Persistence.Sqlite/Repositories/SqliteCompletionNotices.cs),
  [PostgresCompletionNotices.cs](../../../Workflow.Persistence.Postgres/Repositories/PostgresCompletionNotices.cs)

Tests:

- [CompletionNoticeSenderTests.cs](../../../Workflow.Tests/Api/CompletionNoticeSenderTests.cs)
- [CompletionNoticeApiTests.cs](../../../Workflow.Tests/Api/V1/CompletionNoticeApiTests.cs)
- [CompletionNoticesContract.cs](../../../Workflow.Tests/Persistence/CompletionNoticesContract.cs),
  run by [SqliteCompletionNoticesTests.cs](../../../Workflow.Tests/Persistence/SqliteCompletionNoticesTests.cs)
  and [PostgresCompletionNoticesTests.cs](../../../Workflow.Tests.Integration/Persistence/PostgresCompletionNoticesTests.cs)

For callers: [Being told when a run ends](../../rest-api.md#being-told-when-a-run-ends). Design and notes on
how the result differs: [plan 13, G6](../plans/13-run-groundwork.md).
