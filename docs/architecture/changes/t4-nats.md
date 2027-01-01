# T4: messages from NATS, and asking there

A message in a NATS stream starts a workflow, once, or answers a run that waits. An approval can ask through NATS. This is T4 of
[plan 15a](../plans/15a-approvals-and-triggers.md#steps). The rules for messages are those of [T3](t3-message-sources.md). **DotFlow still needs no broker.**

```mermaid
flowchart LR
    A[Administrator] -->|adds| C["<b>Connection</b> events<br/>address, credentials"]
    A -->|adds| S["<b>Source</b> orders<br/>stream, subject"]
    S --> C
    W["Workflow"] -->|"Message step:<br/>source orders"| S
    W -->|"Approval: ask by nats,<br/>connection events"| C
    C --> N[(NATS JetStream)]
```

## Connections

Under Settings → Message connections, or in the server's settings:

```json
"Messages": {
  "Connections": {
    "events": { "Kind": "nats", "Url": "nats://nats.example.com:4222", "SignIn": "user", "User": "dotflow", "PasswordFile": "/run/secrets/nats" }
  },
  "Sources": {
    "orders": { "Kind": "nats", "Connection": "events", "Stream": "ORDERS", "Subject": "orders.>" }
  }
}
```

| Setting | Meaning |
| --- | --- |
| `Url` | `nats://` or `tls://`, also `ws://` and `wss://`. Several servers of one cluster with commas |
| `SignIn` | `none`, `user` (`User`, `Password`), `token` (`Token`) or `credentials` (`Credentials`: what is in a `.creds` file) |

- **Credentials are encrypted and never shown again.** Workflows and sources only name a connection. Whoever isn't an administrator sees its name and kind.
- **If the address changes, the credentials have to be entered again.** Otherwise somebody could have them sent to a server of their own.
- **Each secret can come from a file:** `PasswordFile`, `TokenFile`, `CredentialsFile`, and `SecretFile` for a webhook. Only in the server's settings.
- **The settings win** over a saved connection of the same name, and are locked in the UI. A wrong setting, also a misspelt name, stops the server when it starts.
- **Changing or deleting one that is used** asks first, and names the sources and workflows. Every change is in the audit log.
- **`Workflows`** limits which workflows may ask through it, by id. Without it, all may. Which workflows its messages may start is set at the source.
- **Test** connects and says what it found. After saving, the page does that by itself.

## NATS as a source

| Setting | Meaning |
| --- | --- |
| `Connection`, `Stream` | Required. The stream has to exist; DotFlow creates none |
| `Subject` | Which messages, with `*` and `>`. Without it, all of the stream |
| `Consumer` | The durable consumer. Without it, `dotflow-` and the source's name |
| `StartWith` | When the consumer is new: `all` (default) that is in the stream, or only `new` messages |
| `IdFrom`, `Workflows`, `Enabled` | As for [every source](t3-message-sources.md#sources) |

- **There is no signature.** Who may publish to the subject can start and answer what uses the source. NATS's permissions are the protection, and the page says so.
- **JetStream is required.** Without it a message that is sent while no server listens would be lost. The page says when it is missing.
- **In rules:** `headers['nats-subject']`, `nats-stream`, `nats-sequence` and `nats-time` beside the message's own headers.
- **Another DotFlow on the same stream,** such as one for tests, needs another `Consumer`. Otherwise each gets only some of the messages.
- **Two sources can't share a consumer,** for the same reason.

### From the message to the confirmation

```mermaid
sequenceDiagram
    participant N as NATS
    participant D as DotFlow (any server)
    participant DB as Database
    N->>D: message
    D->>DB: start the run, or store the answer
    alt dealt with, or set aside
        D->>N: ack
    else can't now, such as no database
        D->>N: give back, for 5 s up to 5 min
        N->>D: the same message again
    end
    Note over N,D: If the server dies before the ack,<br/>NATS gives the message to another one
```

- **A message is known by `Nats-Msg-Id`,** otherwise by its stream, number and time. So one that comes again finds the run that it started. The time is there because a stream that was deleted
  and created again counts from 1.
- **All servers share the consumer,** and each message goes to one of them. No cluster is needed for that.
- **One that fails again and again** because of an error is set aside at the tenth attempt, after about 25 minutes. If the engine only says "not now", it is tried for as long as it takes.
- **One with more than 1 MB** is set aside, whole.
- **A consumer that you create yourself** is used as it is, if it asks for an explicit ack. DotFlow changes only its subject, and its number of attempts if that is limited.
- **Deleting a source leaves the consumer in NATS,** so nothing is lost if you add it again. Delete it there if you don't need it.

## Asking over NATS

```json
{ "type": "refund", "question": "Refund {{check.amount}} €?", "askBy": "nats", "connection": "events", "sendTo": "refunds.requests", "deadline": "3d" }
```

- **The message is [the one of `http`](t2-approval-step.md#what-is-sent-with-http),** with its `id` as `Nats-Msg-Id`. The step goes on once a stream has confirmed it. If none takes the subject,
  the step fails and says so.
- **The answer** comes over `answerTo`, the API, or a source and an [answer rule](t3-message-sources.md#answering-a-wait) of the type.
- **Use one subject for questions and another for answers.** A source that also gets the questions would set each of them aside.
- **`remindAfter` works too.** The second message has the same `id` in its body, but another `Nats-Msg-Id`; NATS would drop it as a copy otherwise.
- **Every author can ask through every connection,** unless an administrator limits it to certain workflows. Any subject that its user may publish to can be used, so give the user only the rights that are needed.
- **The limit counts when a question is sent,** also for the second one. A workflow that isn't on the list can be saved, with a warning, but its run fails at the approval.

## When NATS is away

The server starts, and runs go on. The source is tried again after 1 second, then with growing pauses of up to a minute. Its state is on the page and, for callers with
`WorkflowRead`, in `GET /status`:

| State | Meaning |
| --- | --- |
| `listening` | Messages can come |
| `connecting`, `waiting` | Not connected, and why. It is tried again |
| `stopped` | These settings can't work, such as a connection that doesn't exist. It is looked at again when something changes |

Each server tells its own state. **Changes in the UI** count on every server within 30 seconds; turning a source off counts for the next message.

## How it is built

```mermaid
flowchart TD
    subgraph M["Workflow.Messaging: no broker's library"]
        K["IConnectionKind<br/>IReceivedSourceKind<br/>IMessageSender"]
    end
    subgraph NA["Workflow.Messaging.Nats"]
        N1["NatsConnectionKind"]
        N2["NatsSourceKind"]
        N3["NatsSender"]
    end
    subgraph API["Workflow.Api"]
        H["MessageReceiverHost<br/>starts, stops, tries again"]
        R["MessageRouter<br/>all rules"]
        Q["QuestionSender"]
    end
    N1 & N2 & N3 --> K
    H --> K
    H --> R
    Q --> K
```

- **A new broker** is a project with these three, one line in `Program.cs`, and its ways to ask in `ApprovalModule`. The pages need nothing: they are made from the fields that a kind describes.
- **A receiver has one method,** `ReceiveAsync`. Whether it is told about messages or asks for them is its own business.
- **A project of its own,** apart from NATS as a store: the two share nothing but the library, and a server that should not listen to NATS leaves out one line and one reference.

## What is stored

Table `message_connections`: migrations 22 and 23 for SQLite, 21 and 22 for Postgres, 7 and 8 for SQL Server. Sources that were saved before are read as they are.

**Upgrade every server before you change a source.** An older one listens to nothing, and can't read what a newer one has saved: it refuses the messages of such a webhook with `401`.

## Limits

- It needs SQLite, Postgres or SQL Server for the run history, like all messages. NATS as the store keeps no sources.
- A certificate authority of your own has to be known to the operating system. Client certificates can't be set.

## Tests that prove it

| Test | What it shows |
| --- | --- |
| `NatsMessageTests`, real NATS | A server dies between storing and confirming, for a start and for an answer; two servers and 400 messages; given back and delivered again; messages from before the start; asking, reminding and answering with a restart in between |
| `NatsAwayTests`, real NATS | NATS away at the start, back, and away again; no JetStream; the kinds of sign-in |
| `MessageReceiverTests`, without a broker | Secrets, locks, warnings, changes on another server, what is too large or fails for ever |
| `RunWaitStoreContract.Messages`, on SQLite, Postgres and SQL Server | Connections in the store |
| `MessageConnectionsUiTests`, `MessageSourcesUiTests` | The pages |
