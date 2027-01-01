# T3: messages start and resume workflows

Another system sends a signed message. It starts a workflow, once, or answers a run that waits, such as an approval. This is T3 of
[plan 15a](../plans/15a-approvals-and-triggers.md#messages-that-come-in). Webhooks are the first kind of source; [NATS](t4-nats.md) uses the same rules, and AWS follows.

## How it works

```mermaid
flowchart LR
    X[Other system] -->|"POST /messages/orders,<br/>signed"| S{"Signature<br/>right?"}
    S -- no --> N[401]
    S -- yes --> R{"Which rules<br/>fit?"}
    R -->|"Message step<br/>of a workflow"| A["Start a run,<br/>once per message"]
    R -->|"answer rule<br/>of a type"| B["Answer the wait<br/>with this reference"]
    R -->|none| C[Ignore it]
    R -->|"can't tell"| D["Set it aside,<br/>somebody looks"]
```

| Who | Sets up | Where |
| --- | --- | --- |
| Administrator | the **source**: name, signature, secret | Settings → Message sources, or the server's settings |
| Author | the **start**: a *Message* step at the beginning of the workflow | Designer |
| Administrator | the **answer**: how messages answer a type of wait | Settings → Wait types |

## Starting a workflow

```json
{ "id": "m", "moduleId": "builtin.message", "properties": { "source": "orders", "onlyIf": "body.event === 'created'" } }
```

Its outputs are `body`, `id`, `headers`, `query` and `receivedAt`, so the next step uses `{{m.body.order}}`. A workflow can have one such step, with nothing before it. Started by hand,
it uses the setting *Sample body*.

**Once per message.** The sender's id of a message is the run's [idempotency key](g5-idempotent-start.md), for each workflow. A message that is delivered again finds the run it started, for as
long as that run is kept, and also if many deliveries come at the same moment.

| Signature | The id is at |
| --- | --- |
| `hmac-sha256`, `key` | the header `X-Message-Id` |
| `github` | the header `X-GitHub-Delivery` |
| `stripe` | `body.id` |

`IdFrom` names another place. **A message without an id starts a run each time it comes**, because nobody can tell a repetition from a second order. The page says so when you try one.

## Answering a wait

A rule belongs to the type of wait, and says where things are in the message:

```json
"answers": [{
  "source": "bank", "referenceFrom": "body.reference",
  "onlyIf": "body.kind === 'decision'",
  "yesIf": "body.decision === 'APPROVED'", "noIf": "body.decision === 'DENIED'"
}]
```

| Part | Meaning |
| --- | --- |
| `referenceFrom` | Required. The reference that DotFlow sent with its question (`run/step`), or the [approval's own](t2-approval-step.md#own-references) |
| `onlyIf` | Which messages are answers. Without it, all of the source |
| `yesIf` and `noIf` | Both or none. Without them the message needs `"approved": true` or `false` itself. One that is neither is set aside, so nothing unexpected counts as a no |
| `answerFrom` | What the run gets. Without it, the whole body |

- **The store checks it:** the rule gives the type the way `source:bank`, and only messages of that source can answer in this way.
- **Requests and answers can share a source.** A message without a reference isn't taken for an answer if it starts a workflow, unless `onlyIf` says that it is one.
- **All parts are expressions** in JavaScript over `body`, `headers` (names in lower case) and `query`. If a part of a message can be missing, write `body.order?.total`.
- **A plain wait with a type** can be answered like this too, with the reference `run/step`.

## What the sender hears

| Outcome | Status | When |
| --- | --- | --- |
| `started`, `answered` | `202` | It is stored |
| `repeated` | `200` | It came before, or the wait was answered already |
| `tooLate` | `200` | The wait or its run is over. Sending it again wouldn't help |
| `ignored` | `200` | No rule is for it |
| `setAside` | `202` | DotFlow keeps it, and somebody has to look |
| | `401` | The signature is missing or wrong. Why, is only in the log |
| | `404` | There is no such source, or it is off |
| | `413` | More than 1 MB |
| | `503` | Nothing could be stored. Send it again |

## Set aside

Nothing disappears because of a mistake. A message is set aside when its reference is missing or unknown, when it is neither a yes nor a no, when a rule can't be checked, when a workflow can't be
started, or when it fits a start **and** an answer. In the last case DotFlow does neither, because a repeated answer could otherwise start a new run.

Under *Messages* the page shows why. After you have put the rule right, **Try again** sends it through once more. The last 20 messages of each source are kept, and those set aside for 30 days, all
encrypted.

**What would it do?** shows for any body, or one of the last messages, which rules fit and why not. Nothing is started or answered.

## Sources

```json
"Messages": {
  "Sources": {
    "orders": { "Signature": "hmac-sha256", "Secret": "…", "Workflows": ["0198…"] }
  }
}
```

- **Every source needs a signature:** `hmac-sha256` (of the body, as hex in `X-Signature`), `github`, `stripe`, or `key` (the secret as a bearer token, for senders that can't sign). The secret has at least 16
  characters, is stored encrypted and never shown again.
- **`Workflows`** limits which workflows a source may start. Without it every author can use it.
- **In the settings and in the UI,** the settings win and replace a saved source of the same name, as for wait types.
- **Turning a source off, limiting it or deleting it** asks first, if workflows or types use it.
- **Signatures, keys and cookies** are removed from the headers before a run or anybody sees them.
- **Who sees messages:** whoever may write workflows, because messages can have personal data.

## The older webhooks

`/webhooks/{id}` works as before, also without a signature and without recognising repeated deliveries. Use a source for anything new.

## What is stored

| Table | New |
| --- | --- |
| `message_sources`, `source_messages` | The sources, and the last messages with what became of them |
| `workflows` | `message_source`, written with each save, so that a message finds its workflows |
| `wait_types` | `answers` |

Migration 21 for SQLite, 20 for Postgres, 6 for SQL Server. **Upgrade every server before you use this:** on an older one, saving a wait type turns its answers by message off.

## Not built yet

NATS came with [T4](t4-nats.md). Missing are AWS (T5), SQL tables (T7), and an own reference for a plain wait with *Expect a message*.

## Tests that prove it

| Test | What it shows |
| --- | --- |
| `MessageApiTests` | The whole way through the real server: started once, also by twelve deliveries at once; an approval answered after a restart; set aside and tried again; signatures; who may do what |
| `RunWaitStoreContract.Messages`, on SQLite, Postgres and SQL Server | Sources, kept messages, the workflows of a source, and that only the named source answers |
| `MessageSourcesUiTests`, `WaitTypesUiTests` | The pages |
