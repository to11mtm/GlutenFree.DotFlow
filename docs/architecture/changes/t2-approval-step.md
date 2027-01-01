# T2: the approval step

One step asks for a decision, waits for it, and goes on as approved, rejected or timed out. Before, this took an address, an HTTP request, a
wait and a condition. This is T2 in [plan 15a](../plans/15a-approvals-and-triggers.md#steps).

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
| `askBy` | `none` (default): only listed, in the monitor and the API. `http`: sent to `url`. `task`: a task in the [task service](../../../process/README.md). `nats`: [published to a stream](t4-nats.md#asking-over-nats), with `connection` and `sendTo` |
| `url`, `bearerToken`, `headers` | Where to ask. For `task` the address of the service, without a path |
| `taskType`, `askedBy` | For `task`: the type there if it has another name, and the person who asks |
| `reference` | Optional. [An own reference](#own-references), such as an order number |
| `remindAfter` | Optional, for `http` and `nats`. When to [ask once more](#asking-again) |
| `deadline` or `noDeadline` | As for a wait |

| Port | Carries |
| --- | --- |
| `approved`, `rejected` | The answer, with its comment and further fields. With it: `answeredBy`, `answeredAt` |
| `timedOut` | The time. It never counts as approved |
| `replaced` | The `executionId` of the run that [took its place](#two-runs-with-the-same-reference) |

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
  "id": "0198…/approval", "type": "refund", "reference": "0198…/approval", "executionId": "0198…", "nodeId": "approval",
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

## Own references

Every approval has a reference: the run and the step (`0198…/approval`). It is unique, so nothing can be mixed up. Whoever answers can use it instead of the address:

```http
POST /api/v1/waits/answer
{ "type": "refund", "reference": "0198…/approval", "answer": { "approved": true } }
```

**Set your own only if the other side can't send ours back,** for example because it knows nothing but the order number. It is compared exactly, can have 200
characters, and isn't a secret. If its template comes out empty, the run fails.

### Two runs with the same reference

An own reference belongs to one approval of a type, **until its run ends**. So a repeated answer can never reach another run.

```mermaid
flowchart TD
    N["A new approval:<br/>type order, reference 1234"] --> Q{"Does another run<br/>have it?"}
    Q -- no --> S[Store it, then ask]
    Q -- yes --> T{"Does the type<br/>replace?"}
    T -- "no (default)" --> F["Fails before anybody is asked.<br/>The error names the other run<br/>and what is different"]
    T -- yes --> R["The older approval ends<br/>through 'replaced'"] --> S
```

- **The error names what is different, not the values**: whoever sees the new run may not be allowed to see the other one.
- **To replace,** set `Replaces` on the type, in the settings or under Settings → Wait types. If the other system returns only the order number, a late answer to the
  older question can be taken for the newer one. The page says so.
- **The other side isn't told** that the older question is void. Its answer gets `410`.
- **At the same moment:** claims of one type come one after the other, because each locks the type. The run that has the reference is never locked together with
  the new one, so two runs can't wait for each other.

## Asking again

With `remindAfter`, the same message is sent once more if there is no answer by then, with the same `id` and `"reminder": true`. The run stays put aside. If the other side
can't be reached or refuses, it is tried every 5 minutes until it works or the approval is over. The request is stored encrypted until then, with its key.

The task service reminds people itself, so this is only for `http` and `nats`. Nothing is ever approved by itself.

## How it ended

A run keeps how its last approval ended: `decision` is `approved`, `rejected`, `timedOut` or `replaced`, in the list of runs and in a run's details, and stays after the run. So
a run that was rejected is *Completed*, and the list says "rejected".

## In the UI

- **Workflows → New with an approval** opens a workflow to start from. The type is left open: only an administrator can say who may answer.
- **The designer** offers the server's types, and shows only the settings that the chosen way of asking needs.
- **On the page of a run** there are the question, the values, a comment, and *Approve* and *Reject*.
- **The history of a workflow** shows how approvals ended.
- **Saving a workflow** says how many waits of its runs are open. They go on with the revision they started with.
- **The page for scripts** is called *Script approvals* now, so that nobody looks for these there.

## With the task service

The type has to allow the way `address`, because the service answers there; the check when saving says so (`MA008`). `Signals:PublicUrl` has to be set.
`Answers:Allowed` in the service has to contain DotFlow's address, as before.

## What is stored

| Table | New |
| --- | --- |
| `run_waits` | `question` and `reminder`, encrypted like the answers; `reference`, `replaced_by`, `remind_at` |
| `wait_types` | `replaces` |
| `executions` | `decision` |

Migrations 19 and 20 for SQLite, 18 and 19 for Postgres, 4 and 5 for SQL Server. What is in `run_waits` is deleted when the run ends.

**Upgrade every server before using the step.** An older one doesn't know it, and would take any answer.

## Not built

- **Waiting in line:** a new run that waits until the older one with the same reference has ended. Plan 15a names it as a third choice beside failing and replacing.
- **An own reference for a plain wait,** and *Expect a message*. They come with the messages (T3).

## Tests that prove it

| Test | What it shows |
| --- | --- |
| `ApprovalApiTests` | The whole way through the real server: all ways out, wrong answers, an answer while it still asks, `http` and `task`, a refused question, the hidden address, references, replacing, asking again |
| `ApprovalModuleTests` | What counts as yes and no, and what is missing |
| `RunWaitStoreContract`, on SQLite, Postgres and SQL Server | The question is kept until it is answered. One of many runs gets a reference; replacing; reminders are taken once; how an approval ended |
| `WholeWayTests` in `Processes.Tests.DotFlow` | With the real task service, and DotFlow killed while somebody decides |
