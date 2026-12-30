# T2: the approval step

One step asks for a decision, waits for it, and goes on as approved, rejected or timed out. Before, this took an address, an HTTP request, a
wait and a condition. This is the first part of T2 in [plan 15a](../plans/15a-approvals-and-triggers.md#steps).

## What it does

```mermaid
flowchart LR
    A[Prepare] --> B{{"<b>Approval</b><br/>type, question, values,<br/>ask by, deadline"}}
    B -- approved --> C[Do it]
    B -- rejected --> D[Say no]
    B -- timedOut --> E[Tell somebody]
```

| Setting | Meaning |
| --- | --- |
| `type` | Required. Who may answer, and how ([types](t1-wait-types.md#types)) |
| `question` | Required, up to 2,000 characters. `{{…}}` works |
| `values` | What is to be judged. At most 64 KB together with the question. **Everybody who may answer sees it**, so no secrets |
| `askBy` | `none` (default): only listed, in the monitor and the API. `http`: sent to `url`. `task`: a task in the [task service](../../../process/README.md) |
| `url`, `bearerToken`, `headers` | Where to ask. For `task` the address of the service, without a path |
| `taskType`, `askedBy` | For `task`: the type there if it has another name, and the person who asks |
| `deadline` or `noDeadline` | As for a wait |

| Port | Carries |
| --- | --- |
| `approved`, `rejected` | The answer, with its comment and further fields. With it: `answeredBy`, `answeredAt` |
| `timedOut` | The time. It never counts as approved |

A way out that leads nowhere just ends. So a rejection without a next step ends the run as *Completed*.

## Ask, save, wait

```mermaid
sequenceDiagram
    participant S as Approval step
    participant D as Store
    participant O as Whoever is asked
    S->>D: type and question of this approval
    S->>O: the question, with an id
    O-->>D: may answer at once
    S->>D: wait begins
    Note over S,D: the run is put aside. Servers can restart
    O->>D: { "approved": true, "comment": "ok" }
    D->>S: go on through "approved"
```

- **The approval is stored before anybody is asked**, so even an answer that comes while the step is still asking finds it.
- **If the server dies after asking,** a server that goes on with the run asks again, with the same `id` (for the task service: the same `key`, which gives the
  same task). A server without a cluster doesn't go on with such a run, as with any step that was running.
- **If it can't be asked,** because of no connection or an answer other than `2xx`, the step fails and says what came back. Its *On error* setting counts.
- **It is sent by the HTTP step,** so the same [rules for outgoing HTTP](../../outbound-http.md) apply.
- **The checkpoint format is the same.** Which way to go is decided from the answer and the run's own revision of the workflow.

## What is sent with `http`

```json
{
  "id": "0198…/approval", "type": "refund", "executionId": "0198…", "nodeId": "approval",
  "question": "Refund 120 € to A. Miller?", "values": { "amount": 120 }, "deadline": "2027-01-02T09:00:00+00:00",
  "answerTo": "https://flow.example.com/api/v1/signals/…"
}
```

`answerTo` is missing when the type takes no answers at an address, or the server has no `Signals:PublicUrl`. Then the other side answers through the
[API](../../rest-api.md#waits-apiv1waits), with `executionId` and `nodeId`. The address is a secret and is hidden in the history, also when the other side repeats it in an error.

## What counts as an answer

| Answer | Result |
| --- | --- |
| `{ "approved": true }` or `false`, with any further fields | Counts |
| `{ "agreed": true }` or `false` | Counts too: that is what the task service sends |
| Anything else, or both fields and they differ | `400`, and the approval stays open |

The check is where all answers come in. Somebody who may not answer gets `403` and doesn't learn more.

## In the UI

- **Workflows → New with an approval** opens a workflow to start from. The type is left open: only an administrator can say who may answer.
- **The designer** offers the server's types, and shows only the settings that the chosen way of asking needs.
- **On the page of a run** there are the question, the values, a comment, and *Approve* and *Reject*.

## With the task service

The type has to allow the way `address`, because the service answers there; the check when saving says so (`MA008`). `Signals:PublicUrl` has to be set.
`Answers:Allowed` in the service has to contain DotFlow's address, as before.

## What is stored

`run_waits.question`: the question and values, encrypted like the answers. Migration 19 for SQLite, 18 for Postgres, 4 for SQL Server. It is deleted when the run ends.

**Upgrade every server before using the step.** An older one doesn't know it, and would take any answer.

## Not built yet

The second part of T2: references of your own (such as an order number) and what happens when two runs have the same, *replace*, a reminder before the deadline, the
warning when a workflow is published while runs wait, and "rejected" in the list of runs.

## Tests that prove it

| Test | What it shows |
| --- | --- |
| `ApprovalApiTests` | The whole way through the real server: the three ways out, wrong answers, an answer while it still asks, `http` and `task`, a refused question, the hidden address |
| `ApprovalModuleTests` | What counts as yes and no, and what is missing |
| `RunWaitStoreContract`, on SQLite, Postgres and SQL Server | The question is kept until it is answered |
| `WholeWayTests` in `Processes.Tests.DotFlow` | With the real task service, and DotFlow killed while somebody decides |
