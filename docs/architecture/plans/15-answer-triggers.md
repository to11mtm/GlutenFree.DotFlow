# Plan 15: more ways to continue a waiting run

**Status:** being decided, 2026-12-30. Q3, Q4 and Q5 are answered by the owner, Q1, Q2 and Q6 are open ([Decisions](#decisions)). T0 is built,
nothing else. It continues [plan 14](14-durable-wait.md), whose store and engine stay as they are apart from a few optional columns.
Code facts are from `feature/workflow-engine` @ `0db13a2`, by reading the code.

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

**A wait has a type and a key.** The type says what kind of answer it needs, such as `payment` or `refund-approval`, and carries the
rules: who may answer, and in which ways. The key says which one, such as the order number `{{order.id}}`. A message with that type and key
finds the wait.

```mermaid
flowchart LR
    ADR["Secret address<br/>(today)"] --> SVC
    UI[Custom UI] -->|"signed in: run and node,<br/>or type and key"| SVC
    WH[Webhook] -->|"signed: type and key"| SVC
    subgraph Listeners
        N[NATS] --- Q[AWS SQS] --- S["SQL table<br/>(later)"]
    end
    Listeners -->|type and key| SVC
    SVC["Answer service<br/>find, check, store, wake"] --> DB[("run_waits<br/>wait_types")]
    SVC -. "be quick" .-> SUP[Supervisor]
    SCAN[Scan every 5 s] --> DB
    SCAN --> SUP
    SUP --> RUN[Run goes on]
```

## Do we need a broker?

**No.** DotFlow needs none, and a server without one loses nothing: the waits, the answers and the wake-up are all in DotFlow's own database.
A custom UI and webhooks answer over plain HTTP. A listener is only for senders that **already** publish to a broker.

```mermaid
flowchart TD
    S{"Can the sender<br/>call DotFlow over HTTP?"}
    S -- yes --> R{"Does it try again by itself<br/>when DotFlow is down?"}
    R -- "yes, or a person does" --> HTTP["API or webhook<br/><b>no broker</b>"]
    R -- no --> B{"Is there a broker<br/>it can publish to?"}
    S -- "no: other network,<br/>or it only publishes events" --> B
    B -- yes --> L[Listener for that broker]
    B -- no --> D{"Can it write<br/>to a database?"}
    D -- yes --> SQL["SQL polling, later<br/><b>no broker</b>"]
    D -- no --> SMALL["A small program that<br/>calls the API"]
```

What a broker adds, compared with a call:

| | HTTP call | Broker |
| --- | --- | --- |
| DotFlow is down for ten minutes | The sender has to try again | The message waits |
| The network lets nobody in | Doesn't work | Works: DotFlow connects outwards |
| Several systems want the same event | The sender calls each | The sender publishes once |
| What has to be run and paid for | Nothing more | The broker |

- **Don't install a broker for this.** If the sender can be changed, let it call the API.
- **DotFlow never sends its own messages through it.** A listener takes a message, stores the answer in the database and confirms.
  Which broker it was makes no difference after that.

## What the author sees

```mermaid
flowchart LR
    A[Create order] --> B["Expect a message<br/>for: wait<br/>type: payment<br/>key: order number"]
    B --> C["HTTP request:<br/>ask for the payment"]
    C --> D{{"Wait<br/>deadline 2 days"}}
    D -- received --> E[Ship]
    D -- timedOut --> F[Cancel the order]
```

| Node | Settings | Outputs |
| --- | --- | --- |
| **Wait** (`builtin.wait`) | new, optional: `type`, `key` | new: `answeredBy` |
| **Expect a message** (`builtin.expect-message`), new | `for`: the wait node; `type`; `key` | none; it only has to run before the request |

- **Why a second node?** A payment can be confirmed before the run gets to its wait. *Expect a message* registers the key before the
  request goes out, as *Signal address* does for the token. If the wait sets the key itself, an earlier message finds
  nothing and depends on the sender trying again.
- **If both set them, they must be equal**, otherwise the run fails at the wait.
- **The key isn't a secret.** It is stored and shown in plain text, so it must not be a password or a token.
- **A wait without a type and key** can't be answered by webhooks or listeners. Its address and the signed-in API still work.

## Who may answer

The rules belong to the wait's type, and **the store enforces them**: `SignalAsync` gets who answers and in which way, and checks the type's rule in
the same transaction that saves the answer. So no endpoint, listener or later feature can forget the check. Listing waits filters in the
query, for the same reason.

```mermaid
erDiagram
    wait_types ||--o{ wait_type_responders : "may be answered by"
    wait_types |o--o{ run_waits : "sets the rules for"
    wait_types {
        string id PK "refund-approval"
        string display_name
        string ways "address, api, webhook, listener"
        bool from_settings "locked in the UI"
    }
    wait_type_responders {
        string wait_type FK
        string kind "role or caller"
        string value "RefundApprover"
    }
    run_waits {
        string execution_id PK
        string node_id PK
        string wait_type "new, optional"
        string wait_key "new, optional"
        string answered_by "new"
    }
```

| The wait's type | Who may answer through the API | Secret address |
| --- | --- | --- |
| none, or it names nobody | `Responder` and `Admin`, for the whole server | works, as today |
| names roles or callers | **only those.** `Responder` and `Admin` aren't enough | off, unless the type allows it |

- **Roles are ordinary names.** API keys and JWTs already carry any role name, so `RefundApprover` needs no new sign-in, only a type that names it.
- **The rule at the time of the answer counts**, not the one from when the wait began. Somebody who loses the role can't answer any more, and a
  new colleague can.
- **An administrator who isn't named can change the type**, which goes to the audit log. There is no silent way around the rule.
- **A webhook or listener is bound to one type** by whoever sets it up. If the type doesn't allow that way, nothing gets through.
- **With `Api:Auth:Require` off** nobody knows who is calling. So a type that names somebody can't be answered through the API there; the reply says why.
- **The author chooses the type**, and could choose a freer one. Changes to a workflow are in the audit log. Limiting who may use a type
  isn't planned.
- **Which person of several, stand-ins, two approvals:** still the task service of [plan 12](12-process-engine-solution.md). It decides, then answers the wait
  as one caller.
- **Types are managed** in the server's settings (locked in the UI) and in the UI by administrators, as trusted publishers are today. Those from
  the settings are written to the table at the start, so that the store has one place to look.

### Overriding (after the first version)

An override is an answer from somebody whom the type doesn't name, for example when everybody who may answer is ill. Planned: a permission
of its own, per type; a reason is required; `answeredBy`, history and the audit log say that it was an override. A second kind, where a single
wait narrows or replaces its type's rule (`{{order.region}}-approver`), can follow. Neither needs a change to what is stored now: `answered_by`
is a small JSON object from the start, so the reason has a place.

## Types and keys

A unique index on type and key where there is a key.

| Rule | Why |
| --- | --- |
| Compared exactly, upper and lower case included; at most 200 characters each | No surprises between SQLite, Postgres and SQL Server |
| **One run per type and key** at a time. What a second run does is open, see below | Answering "one of them" would be a guess. Answering all of them is another feature (events) |
| **The pair is kept until the run ends**, not only until the answer | A repeated message must find "already answered", and must never answer somebody else's wait |
| Registering again from the same node of the same run is fine | A run that was resumed runs the node again |
| Two waits of one run can't have the same pair: use two types | A repeated first message would answer the second wait |
| Types count for the whole server, not per workflow | A listener knows a type, not a workflow |

Looking a pair up and storing the answer needn't be one transaction: the pair always belongs to the same run and node, and `SignalAsync`
notices if that run has ended.

The two nodes register the pair before the wait begins, so **the checkpoint format doesn't change** and runs that wait today go on
as before.

### When the pair is taken (Q1, open)

A shop's workflow: ask for the payment of order 1234, wait up to 2 days, ship, wait for the carrier's *delivered*, end. The run lasts a week and
has the pair `payment` + `1234` all that time.

| What happens | What a second run should do | Fits |
| --- | --- | --- |
| **A.** The shop sends the order twice | Nothing: it is the same order. The start's idempotency key ([G5](../changes/g5-idempotent-start.md)) already gives the first run back | `fail`, as a safety net |
| **B.** The order was changed while the first run waits for the payment | Take over: the old payment request is void | `replace` |
| **C.** A nightly run asks for an approval for customer 77, and yesterday's is still unanswered | Skip tonight, or wait for its turn. Failing every night would only be noise | `in-line`, or don't start at all |
| **D.** The payment comes in two parts, deposit and rest | Not a second run: two waits in one run, with the types `deposit` and `balance` | |
| **E.** The key is wrong by mistake, such as the customer's number instead of the order's | Say so at once | `fail` |

**Suggested:** the type says what happens, as a task type does in [plan 12c](12c-task-service.md).

| `whenTaken` | Meaning |
| --- | --- |
| `fail` (default) | The node fails, and the error names the run that has the pair |
| `in-line` | The run waits at *Expect a message* until the other run has ended, then goes on. Its own deadline counts from then |
| `replace` | The older run's wait ends as *replaced*, on a port of its own, and the new run gets the pair. Messages that were sent for the old one can't be told apart, so this is only for keys where that does no harm |

**Making the easy case safe,** whatever is chosen:

- *Expect a message* belongs before the first step that does something outside. Then a second run stops before it has asked for a second payment. The
  designer suggests this order.
- **Case C is really about schedules.** DotFlow doesn't run schedules yet ([plan 11](11-business-process-options.md), A7). When it does, "is the last run
  still going?" is a setting of the schedule: skip (default), wait, or start anyway. Then the easy case never gets as far as a taken pair.

## The answer service

```text
AnswerAsync(target, body, by) → Stored | AlreadyAnswered | TimedOut | RunOver | NoWait | NotAllowed | Unusable | StoreDown
  target: run and node, or type and key
  by:     address | user:{id} (for whom) | webhook:{id} | listener:{name}
```

- **The checks are the ones of today's endpoint:** at most 1 MB, JSON in UTF-8, at most 32 levels, no U+0000. A message that isn't JSON
  can be taken as text, if the listener says so.
- **The answer is encrypted** before it is stored, as today.
- **`by`** goes to the node's output `answeredBy`, and so to history. For `address` nobody knows more than that it had the address.

## Custom UI

| Endpoint | What |
| --- | --- |
| `GET /api/v1/waits` | Open waits of all runs, paged. Filters: `workflowId`, `type`, `key`, `correlationId` |
| `POST /api/v1/waits/{executionId}/{nodeId}/answer` | Answers one |
| `POST /api/v1/waits/answer` | Answers by `type` and `key` |

- **Who sees what:** callers who may only answer see the waits that they may answer. Whoever may read runs sees all of them, as today.
- **`403`** when the type doesn't allow this caller, and the wait stays open.
- **For whom:** `onBehalfOf` as at a start ([G5](../changes/g5-idempotent-start.md)), so a UI with one API key can say which
  person decided. The type's rule is checked for the caller, never for the person it names.
- **Listed as soon as the run waits**, not only when it is parked: otherwise an approval would be invisible while a branch beside it
  works. For that, the question a waiting node already asks the store also saves the start and the deadline. This is no additional
  round trip.
- **Not signed in:** when `Api:Auth:Require` is off, anybody who reaches the server can list waits, and answer those whose type names nobody.
- The monitor gets an *Answer* button that uses the same API.

## Webhooks

A registered webhook gets a second purpose: **start** a workflow (today) or **answer** a wait.

| Setting | Example | Meaning |
| --- | --- | --- |
| `waitType` | `payment` | Fixed by the registration, never read from the message |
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

Managing webhooks needed no sign-in until T0 ([changes](../changes/README.md)); now every route has a rule, and a test checks it.

## Listeners

A listener takes messages from one place and answers waits of one type. Its settings are those of a webhook plus the connection.

```json
"Listeners": {
  "Connections": {
    "events": { "Kind": "nats", "Url": "nats://…", "CredentialsFile": "…" },
    "aws": { "Kind": "aws", "Region": "eu-central-1", "SignIn": "hosted" }
  },
  "Items": [
    {
      "Name": "payments", "Connection": "events", "Source": "payments.confirmed", "Durable": "dotflow-payments",
      "WaitType": "payment", "KeyFrom": "body.orderId", "NoWaitFor": "15m"
    },
    { "Name": "refunds", "Connection": "aws", "Source": "refund-decisions", "WaitType": "refund-approval", "KeyFrom": "body.refundId" }
  ]
}
```

### Settings and UI

Both, from the first version with listeners.

| | Server's settings | UI |
| --- | --- | --- |
| Who | Whoever installs the server | `Admin` only |
| Changes | Need a restart | Take effect on every server within a minute |
| Secrets | From files or environment variables | Encrypted, and never shown again |
| In the UI | Shown, locked | Editable |
| Both have the same name | This one counts, and the UI says so | |

- **Every change goes to the audit log.** The page also shows whether a listener is connected, its last message and what was set aside, and has a *Test* button.
- **The two use the same format**, so an entry can be moved from one to the other.
- Trusted publishers and outbound HTTP already work like this: locked entries from the settings, saved ones beside them.

### Signing in to AWS

| `SignIn` | Where the rights come from | For |
| --- | --- | --- |
| `hosted` (default) | The role of the machine, container or pod (EC2, ECS, EKS), through the SDK's own search | Servers in AWS. No key is stored anywhere |
| `role` | Takes on another role, by ARN and external id, starting from the hosted one | Queues in another account |
| `keys` | Access key and secret, encrypted | Servers outside AWS, tests |

One part gives all AWS clients their sign-in: SQS, SNS and S3. What there is today:

| Where | Today | Needed |
| --- | --- | --- |
| S3 module | Uses the hosted identity when no keys are set | `role` |
| S3 as file storage (`S3Configuration`) | **Refuses to start without keys** | `hosted` and `role` |
| Packages | Only `AWSSDK.S3` | On EKS with a service account's role, the SDK also needs `AWSSDK.SecurityToken`; without it the sign-in is reported to fail only when it runs. To be proven by a test |

- **The hosted identity belongs to the server, not to whoever uses it.** Give it only the queues and buckets that DotFlow needs. For listeners that is safe
  enough, because only administrators set them up. The S3 module can be used by every author, already today, and the docs have to say so.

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

| Source | Shares work between servers by | Try again later | Set aside | Library | When |
| --- | --- | --- | --- | --- | --- |
| **NATS** JetStream | a durable consumer | negative ack with a delay | a configured subject | `NATS.Net`, already used | First version |
| **AWS SQS** | the queue itself | visibility timeout | the queue's own dead-letter queue | `AWSSDK.SQS`, new | First version |
| **SQL table** | claiming rows | the row's *next try* column | the row's state | none: DotFlow's database connections | After it |
| **MQTT** 5 | a shared subscription, QoS 1 | held back unconfirmed, up to a limit | a configured topic | `MQTTnet`, new | Only if somebody needs it |

- **NATS without JetStream isn't supported**: a message sent while no server listens would be lost without a trace.
- **AWS SNS, EventBridge and S3 events** go through an SQS queue, which each of them can send to. An SNS envelope is unwrapped. So one listener covers them, the
  server needn't be reachable from outside, and nothing is lost while it is down. SNS calling us directly has its own signature and a
  confirmation step; it can follow if somebody can't use a queue.
- **MQTT is the weakest:** it can't give a message back while connected.
- Each source is a project of its own behind one small interface, so a server without AWS doesn't carry its library:

```csharp
public interface IMessageSource
{
    // Calls the handler for each message and does with it what the handler says, until it is cancelled.
    Task RunAsync(Func<IncomingMessage, CancellationToken, Task<MessageVerdict>> handler, CancellationToken ct);
}

public enum MessageVerdict { Done, Later, SetAside }
```

- **Who may publish may answer.** DotFlow can't check who sent a message, so the broker's permissions on the subject or queue are the
  protection. A type can forbid the way `listener` altogether.

### A message nobody waits for (Q2, open)

A message can come and find no wait with its key. DotFlow can't tell why:

| Reason | Example | What helps |
| --- | --- | --- |
| **Too early** | The provider confirms after one second; the run gets to its wait after three | Trying again for a short time |
| **Never** | The key has a typing error, or belongs to a workflow that is gone | Somebody has to look at it |
| **Much too late** | The run was cancelled yesterday | Somebody has to look at it, or nothing |

```mermaid
sequenceDiagram
    participant B as Broker
    participant D as DotFlow
    B->>D: 10:00 paid, order 1234
    D-->>B: nobody waits for 1234, try again later
    Note over D: 10:01 a run begins to wait for 1234
    B->>D: 10:02 paid, order 1234
    D-->>B: stored, confirmed
    B->>D: 10:00 paid, order 9999 (a wrong number)
    D-->>B: try again later, for 15 minutes
    D->>D: 10:15 set aside, an administrator can see it
```

So `NoWaitFor` is how long DotFlow believes in "too early".

- **Too short:** a message that was only early is set aside, and its run waits until the deadline.
- **Too long:** wrong messages go round and round, mistakes show up late, and a run that starts tomorrow with the same key could be answered by yesterday's message.
- **15 minutes** covers a slow step, or a restart in between. With *Expect a message* before the request, "too early" doesn't happen, so the time
  matters only without it.
- **Set aside isn't deleted.** The message is kept where the table above says, and the listener's page shows how many there are.
- **Webhooks have no such time:** they get `404`, and the sender decides whether to try again.
### SQL polling (after the first version)

Another system writes a row, and DotFlow looks every few seconds. It fits the interface above: a verdict becomes an update of the row.

```mermaid
sequenceDiagram
    participant X as Other system
    participant T as Table
    participant D as DotFlow
    X->>T: insert key, answer
    loop every few seconds
        D->>T: claim some new rows, for one minute
        D->>D: answer service
        alt stored, already answered, timed out or run over
            D->>T: done
        else no wait with this key yet
            D->>T: next try in a while
        end
    end
```

- **What the design has to keep possible:** a source that asks instead of being told, a claim that runs out if the server dies, and a message without
  headers. So `IncomingMessage` has an id, a time and a body; headers are optional.
- **The table needs a few columns of ours** (state, claimed until, next try). Only remembering the last id seen would miss rows, because
  a transaction that began earlier can finish later.
- It uses the database connections that DotFlow already stores, and works on SQLite, Postgres and SQL Server.

## Starting workflows the same way

Event triggers are in the model, but nothing runs them ([plan 11](11-business-process-options.md), A7). A listener that **starts** a
workflow needs the same connections and the same verdicts, with the message's id as idempotency key (G5), so that a repeated message
is the same run. The settings leave room for it. It is the last step and can be left out.

## Steps

| Step | What | Usable alone |
| :-: | --- | --- |
| T0 ✅ | Sign-in for the management endpoints that lacked it | Yes |
| T1 ✅ | Answer service, wait types with their rules in the store, `answeredBy`, list and answer waits in the API, role `Responder`, types in settings and UI, button in the monitor | **Custom UIs, with rules per type** |
| T2 | Keys, *Expect a message*, answer by type and key, validator, designer | UIs that know only their own number |
| T3 | Webhooks that answer | **Payment providers, GitHub and others** |
| T4 | Listeners in settings and UI, with NATS | **NATS** |
| T5 | AWS sign-in for SQS, SNS and S3; listener for SQS | **AWS** |
| | *The first version ends here* | |
| T6 | Overriding, with a reason | Emergencies |
| T7 | SQL polling | **Systems that only share a database** |
| T8 | Listeners that start workflows (Q6, open) | Event triggers |

T1 comes first because everything uses the service. T3 and T4 both need T2, but not each other. The AWS sign-in for S3 needs none of the others,
and can be pulled forward.

## Tests that prove it

| Step | Test |
| --- | --- |
| T0 | With `Require` on, every route is refused without a sign-in, except a named list. A new route without a policy fails the test |
| T1 | An answer by address and one by API at once: one is used, `answeredBy` names it |
| T1 | A run that waits beside a working branch is listed. A `Responder` can't start or change anything |
| T1 | Contract tests on SQLite, Postgres and SQL Server: an answer from somebody whom the type doesn't name is refused **by the store**, and the wait stays open |
| T1 | A role is taken away while a run waits: the answer is refused. The type changes: whoever is named now can answer |
| T2 | Contract tests on SQLite, Postgres and SQL Server: two runs ask for one pair at once, one gets it. A resumed node registers again |
| T2 | A message between *Expect a message* and the wait is used |
| T2 | A repeated message after the answer, with a second run asking for the same key: it answers neither |
| T3 | Wrong signature, wrong event kind, no key in the body, unknown key |
| T4, T5 | Real brokers in containers. The server is killed between storing and confirming: the run goes on once |
| T4 | An entry in the settings and one in the UI with the same name; a change in the UI reaches a second server; no secret comes back |
| T5 | S3 file storage and SQS without any key, with the sign-in of a simulated host; an SNS envelope |
| T4, T5 | The message comes before the run asks for the key, and is used on a later try. Two servers and 1,000 messages: 1,000 answers |

Each step gets a page in [changes](../changes/README.md).

## Compatibility

- All new columns, settings and outputs are optional. Addresses that were already sent out keep working.
- **Every server must be upgraded before types and keys are used**, as for the wait itself.
- NATS as run history still has no waits (plan 14). NATS as a *sender* works with SQLite, Postgres or SQL Server as the store.
- T0 changes behaviour with `Require` on: clients that manage webhooks or connections without a sign-in get `401`.

## Not in scope

One message for several runs, waiting for several messages, answering from chat or e-mail, and sending messages to
brokers (a module of its own; the HTTP node covers what has an HTTP API).

## Decisions

By the owner, 2026-12-30.

| # | Question | Decision |
| --- | --- | --- |
| Q3 | Listeners in the server's settings, or managed in the UI? | **Both.** And AWS services must work with the identity of the host (SQS, SNS, S3) |
| Q4 | Which source first? | **NATS and AWS (SQS/SNS)** in the first version. **SQL polling** follows and has the lowest priority, but the design allows for it. MQTT wasn't named, so it isn't planned now |
| Q5 | Is one server-wide `Responder` role enough? | **No.** Who may answer depends on the type of wait, and is enforced in the data model. Overriding is planned for after the first version |
| | Why a broker at all? | It isn't needed, see [Do we need a broker?](#do-we-need-a-broker) |

### Still open

| # | Question | Suggested answer |
| --- | --- | --- |
| Q1 | A second run asks for a type and key that is taken | The type says so: `fail` by default, `in-line` or `replace` ([examples](#when-the-pair-is-taken-q1-open)). Schedules skip while the last run is still going |
| Q2 | A message nobody waits for: how long to try again? | 15 minutes, set per listener; then set it aside ([why](#a-message-nobody-waits-for-q2-open)) |
| Q6 | Should listeners also start workflows (T8)? | Yes, but last |
| Q7 | Who may override, once that is built? | A permission per type. Not automatically every administrator |
