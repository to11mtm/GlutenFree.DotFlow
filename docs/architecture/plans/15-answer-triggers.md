# Plan 15: more ways to continue a waiting run

**Status:** proposal, 2026-12-27. Nothing is built. It continues [plan 14](14-durable-wait.md), whose store and engine stay as they are
apart from a few optional columns. Code facts are from `feature/workflow-engine` @ `a9b00d7`, by reading the code.

## Goal

A waiting run can be continued by a custom UI, by a webhook with a fixed URL, or by a message from NATS, MQTT or AWS, and:

1. however the answer comes, it counts once, and an answer that comes twice or late does no harm;
2. a sender needs only what it knows anyway, such as an order number, and no address of ours;
3. a wait can be answered from outside only in the ways its author and the server's administrator allowed;
4. history says who or what answered.

## What is missing today

The only way in is `POST /api/v1/signals/{token}`. The token names one run and one node, so the sender must have been given it first.

| Sender | Why that isn't enough |
| --- | --- |
| A custom UI | It can't ask which runs are waiting, except run by run, and only once a run is parked. Nothing says who answered |
| A webhook (payment provider, GitHub) | It calls one fixed URL for everything, and says which order it is about in the body |
| A broker | Nothing listens. A message has a subject and a body, no token |

## Two ideas

**One way in.** Every sender ends in the same service, which checks the answer, stores it and wakes the run. What
`SignalEndpoints` does now moves there. `IRunWaitStore.SignalAsync` already makes sure that only the first answer counts.

**A wait can have a name and a key.** The author chooses them: name `payment`, key `{{order.id}}`. A message with that name and key finds
the wait.

```mermaid
flowchart LR
    ADR["Secret address<br/>(today)"] --> SVC
    UI[Custom UI] -->|"signed in: run and node,<br/>or name and key"| SVC
    WH[Webhook] -->|"signed: name and key"| SVC
    subgraph Listeners
        N[NATS] --- M[MQTT] --- Q[AWS SQS]
    end
    Listeners -->|name and key| SVC
    SVC["Answer service<br/>find, check, store, wake"] --> DB[(run_waits)]
    SVC -. "be quick" .-> SUP[Supervisor]
    SCAN[Scan every 5 s] --> DB
    SCAN --> SUP
    SUP --> RUN[Run goes on]
```

## What the author sees

```mermaid
flowchart LR
    A[Create order] --> B["Expect a message<br/>for: wait<br/>name: payment<br/>key: order number"]
    B --> C["HTTP request:<br/>ask for the payment"]
    C --> D{{"Wait<br/>deadline 2 days"}}
    D -- received --> E[Ship]
    D -- timedOut --> F[Cancel the order]
```

| Node | Settings | Outputs |
| --- | --- | --- |
| **Wait** (`builtin.wait`) | new, optional: `name`, `key` | new: `answeredBy` |
| **Expect a message** (`builtin.expect-message`), new | `for`: the wait node; `name`; `key` | none; it only has to run before the request |

- **Why a second node?** A payment can be confirmed before the run gets to its wait. *Expect a message* registers the key before the
  request goes out, as *Signal address* does for the token. If the wait sets the key itself, an earlier message finds
  nothing and depends on the sender trying again.
- **If both set them, they must be equal**, otherwise the run fails at the wait.
- **The key isn't a secret.** It is stored and shown in plain text, so it must not be a password or a token.
- **A wait without a name** can't be answered by webhooks or listeners. Its address and the signed-in API still work.

## Names and keys

New optional columns in `run_waits`: `name`, `wait_key`, `answered_by`, and a unique index on name and key where there is a key.

| Rule | Why |
| --- | --- |
| Compared exactly, upper and lower case included; at most 200 characters each | No surprises between SQLite and Postgres |
| **One run per name and key.** A second run that asks for the same pair fails at that node, and the error says which run has it | Answering "one of them" would be a guess. Answering all of them is another feature (events) |
| **The pair is kept until the run ends**, not only until the answer | A repeated message must find "already answered", and must never answer somebody else's wait |
| Registering again from the same node of the same run is fine | A run that was resumed runs the node again |
| Names count for the whole server, not per workflow | A listener knows a name, not a workflow |

Looking a pair up and storing the answer needn't be one transaction: the pair always belongs to the same run and node, and `SignalAsync`
notices if that run has ended.

The two nodes register the pair before the wait begins, so **the checkpoint format doesn't change** and runs that wait today go on
as before.

## The answer service

```text
AnswerAsync(target, body, by) → Stored | AlreadyAnswered | TimedOut | RunOver | NoWait | Unusable | StoreDown
  target: run and node, or name and key
  by:     address | user:{id} (for whom) | webhook:{id} | listener:{name}
```

- **The checks are the ones of today's endpoint:** at most 1 MB, JSON in UTF-8, at most 32 levels, no U+0000. A message that isn't JSON
  can be taken as text, if the listener says so.
- **The answer is encrypted** before it is stored, as today.
- **`by`** goes to the node's output `answeredBy`, and so to history. For `address` nobody knows more than that it had the address.

## Custom UI

| Endpoint | What |
| --- | --- |
| `GET /api/v1/waits` | Open waits of all runs, paged. Filters: `workflowId`, `name`, `key`, `correlationId` |
| `POST /api/v1/waits/{executionId}/{nodeId}/answer` | Answers one |
| `POST /api/v1/waits/answer` | Answers by `name` and `key` |

- **A new role, `Responder`,** may list and answer waits and nothing else. Today the smallest role that could answer would be
  `Developer`, which may also change workflows.
- **It counts for all waits.** "Only Anna may approve this" isn't in DotFlow: a UI has to check that itself, or use the task service
  of [plan 12](12-process-engine-solution.md).
- **For whom:** `onBehalfOf` as at a start ([G5](../changes/g5-idempotent-start.md)), so a UI with one API key can say which
  person decided.
- **Listed as soon as the run waits**, not only when it is parked: otherwise an approval would be invisible while a branch beside it
  works. For that, the question a waiting node already asks the store also saves the start and the deadline. This is no additional
  round trip.
- **Not signed in:** when `Api:Auth:Require` is off, anybody who reaches the server can list and answer. That is how the whole API works.
- The monitor gets an *Answer* button that uses the same API.

## Webhooks

A registered webhook gets a second purpose: **start** a workflow (today) or **answer** a wait.

| Setting | Example | Meaning |
| --- | --- | --- |
| `waitName` | `payment` | Fixed by the registration, never read from the message |
| `keyFrom` | `body.data.object.metadata.order` | Where the key is; `headers.` and `query.` work too |
| `answerFrom` | `body.data.object` | Optional: which part is the answer; otherwise the whole body |
| `onlyIf` | `body.type` = `payment_intent.succeeded` | Optional: senders use one URL for many kinds of events. Others get `200` and are ignored |

- **A signature is required** for this purpose, unlike today. The URL is fixed and order numbers can be guessed, so without one anybody
  could confirm a payment.

| Result | Status | What senders do |
| --- | --- | --- |
| Stored | `202` | |
| Already answered, or ignored by `onlyIf` | `200` | |
| No wait with this key | `404` | Many try again later, which helps if the run wasn't there yet |
| Timed out, or the run is ending | `410` | |
| Signature wrong | `401` | |
| Store not reachable | `503` | Try again |

**First, a gap to close:** managing webhooks (`/api/webhooks`) never asks for a sign-in, not even with `Api:Auth:Require` on. Anyone
who reaches the server could register a webhook that answers waits. The same is true for `/api/database/connections`,
`DatabaseLinqEndpoints` and `TransformScriptEndpoints`. It has to be closed before webhooks can answer (step T0).

## Listeners

A listener takes messages from one place and answers waits of one name. Its settings are those of a webhook plus the connection.

```json
"Listeners": {
  "Connections": { "events": { "Type": "nats", "Url": "nats://…", "CredentialsFile": "…" } },
  "Items": [
    {
      "Name": "payments", "Connection": "events", "Source": "payments.confirmed", "Durable": "dotflow-payments",
      "WaitName": "payment", "KeyFrom": "body.orderId", "NoWaitFor": "15m"
    }
  ]
}
```

**The server's administrator sets them up**, in its settings. They hold credentials, and a listener decides who can answer. A screen for
them can follow (Q3).

### What happens to a message

```mermaid
flowchart TD
    MSG[Message] --> K{"Key and answer<br/>readable?"}
    K -- no --> DEAD["Set aside,<br/>log an error"]
    K -- yes --> S[Answer service]
    S -->|"stored, already answered,<br/>timed out, run over"| ACK[Confirm]
    S -->|no wait with this key| AGE{"Older than<br/>NoWaitFor?"}
    AGE -- no --> LATER["Give back,<br/>try again later"]
    AGE -- yes --> DEAD
    S -->|store not reachable| LATER
```

- **A message is confirmed only after the answer is stored.** If the server dies in between, it comes again and finds "already answered".
- **Every server listens**, and the broker hands each message to one of them. If two get it, the store decides. So this needs neither a
  cluster nor a leader.
- **Brokers down:** the listener reconnects with growing pauses. The server starts anyway, runs go on, and the health page shows it.

| Broker | Shares work between servers by | Try again later | Set aside | Library |
| --- | --- | --- | --- | --- |
| **NATS** JetStream | a durable consumer | negative ack with a delay | a configured subject | `NATS.Net`, already used |
| **MQTT** 5 | a shared subscription, QoS 1 | held back unconfirmed by the listener, up to a limit | a configured topic | `MQTTnet`, new |
| **AWS SQS** | the queue itself | visibility timeout | the queue's own dead-letter queue | `AWSSDK.SQS`, new |

- **NATS without JetStream isn't supported**: a message sent while no server listens would be lost without a trace.
- **AWS SNS and EventBridge** go through an SQS queue. An SNS message wrapped in its envelope is unwrapped. SNS can't call our
  webhooks directly: it has its own signature and a confirmation step.
- **MQTT is the weakest:** it can't give a message back while connected. *Expect a message* avoids needing that.
- Each broker is a project of its own behind one small interface, so a server without MQTT doesn't carry its library:

```csharp
public interface IMessageSource
{
    // Calls the handler for each message and does with it what the handler says, until it is cancelled.
    Task RunAsync(Func<IncomingMessage, CancellationToken, Task<MessageVerdict>> handler, CancellationToken ct);
}

public enum MessageVerdict { Done, Later, SetAside }
```

- **Who may publish may answer.** DotFlow can't check who sent a message, so the broker's permissions on the subject or queue are the
  protection.

## Starting workflows the same way

Event triggers are in the model, but nothing runs them ([plan 11](11-business-process-options.md), A7). A listener that **starts** a
workflow needs the same connections and the same verdicts, with the message's id as idempotency key (G5), so that a repeated message
is the same run. The settings leave room for it. It is the last step and can be left out.

## Steps

| Step | What | Usable alone |
| :-: | --- | --- |
| T0 | Sign-in for the management endpoints that lack it | Yes, and it shouldn't wait for the rest |
| T1 | Answer service, `answeredBy`, list and answer waits in the API, role `Responder`, button in the monitor | **Custom UIs** |
| T2 | Name and key, *Expect a message*, answer by key, validator, designer | UIs that know only their own number |
| T3 | Webhooks that answer | **Payment providers, GitHub and others** |
| T4 | Listeners, with NATS | **NATS** |
| T5 | MQTT and SQS, one after the other | **MQTT, AWS** |
| T6 | Listeners that start workflows | Event triggers |

T1 comes first because everything uses the service. T3 and T4 both need T2, but not each other.

## Tests that prove it

| Step | Test |
| --- | --- |
| T0 | With `Require` on, every route is refused without a sign-in, except a named list. A new route without a policy fails the test |
| T1 | An answer by address and one by API at once: one is used, `answeredBy` names it |
| T1 | A run that waits beside a working branch is listed. A `Responder` can't start or change anything |
| T2 | Contract tests on SQLite and Postgres: two runs ask for one pair at once, one gets it. A resumed node registers again |
| T2 | A message between *Expect a message* and the wait is used |
| T2 | A repeated message after the answer, with a second run asking for the same key: it answers neither |
| T3 | Wrong signature, wrong event kind, no key in the body, unknown key |
| T4, T5 | Real brokers in containers. The server is killed between storing and confirming: the run goes on once |
| T4, T5 | The message comes before the run asks for the key, and is used on a later try. Two servers and 1,000 messages: 1,000 answers |

Each step gets a page in [changes](../changes/README.md).

## Compatibility

- All new columns, settings and outputs are optional. Addresses that were already sent out keep working.
- **Every server must be upgraded before a name and key are used**, as for the wait itself.
- NATS as run history still has no waits (plan 14). NATS as a *sender* works with SQLite or Postgres as the store.
- T0 changes behaviour with `Require` on: clients that manage webhooks or connections without a sign-in get `401`.

## Not in scope

One message for several runs, waiting for several messages, permissions per wait, answering from chat or e-mail, and sending messages to
brokers (a module of its own; the HTTP node covers what has an HTTP API).

## Decisions needed

| # | Question | Suggested answer |
| --- | --- | --- |
| Q1 | A second run asks for a name and key that is taken: fail it, or let both wait? | Fail it. It shows a wrong key at once instead of a wrong answer later |
| Q2 | A message nobody waits for: how long to try again? | 15 minutes, set per listener; then set it aside. Keeping it for a run that starts tomorrow could answer the wrong one |
| Q3 | Listeners in the server's settings, or managed in the UI? | Settings first. A screen needs stored credentials and an audit trail, and can use the same format |
| Q4 | Which broker first? | NATS: the library and a test container are here already. If your first real case is AWS or MQTT, that one |
| Q5 | Is a server-wide `Responder` role enough for the custom UI? | Yes for now. Who may approve what belongs to the task service |
| Q6 | Should listeners also start workflows (T6)? | Yes, but last |
