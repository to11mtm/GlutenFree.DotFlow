# Plan 12, milestone 1: the task service

**Status:** design, 2026-12-27, to be accepted. Step S1 (templates) is built. It proves [cases 1 and 2](12a-cases-and-products.md#the-cases), import and
release approval, with DotFlow unchanged. Decisions D1 to D10 of [plan 12](12-process-engine-solution.md#architecture) apply.

## Goal

1. A DotFlow workflow, or anything that can call a URL, asks people for a decision and gets the answer exactly once.
2. People find it in an inbox, see what they decide about, and decide in a minute.
3. Afterwards anybody with access can see who decided what, for whom, why, and what they saw.
4. Trying it takes one command.

## How it looks from outside

```mermaid
sequenceDiagram
    participant D as DotFlow run
    participant T as Task service
    participant P as Approver
    D->>D: Signal address for the wait
    D->>T: POST /tasks: type, values, address, key
    T-->>D: 201, or 200 when the key is known
    D->>D: Wait: leaves memory
    T->>P: E-mail with a link
    P->>T: Approve, after signing in
    Note over T: answer, history and outbox<br/>in one transaction
    T->>D: POST to the address: outcome, who, why
    D->>D: goes on
```

```json
{
  "type": "import-approval", "key": "run-7f3a/approve", "subject": "price-import",
  "askedBy": "dotflow", "correlationId": "import-2027-01-14",
  "answerTo": "https://dotflow.example/api/v1/signals/…",
  "values": { "rows": 4212, "added": 180, "changed": 3995, "removed": 37, "last": 212, "file": "prices.csv", "sample": [] }
}
```

The answer that is sent back:

```json
{ "taskId": "…", "outcome": "approve", "by": [{ "name": "Anna Berg", "for": null, "at": "…" }], "comment": null, "content": "sha256:…" }
```

## Task types

The caller sends a **type** and values, not who decides or how it looks. The type says that, and belongs to the people who own the decision:

| Part of a type | Example |
| --- | --- |
| Page and shared parts | A [template](12b-templates.md) |
| Who | People and groups |
| How many | One, all, or 2 of them; "not who asked" |
| Outcomes | `approve` "Load {{rows}} rows"; `reject` "Refuse the file", needs a reason |
| When | Due after 2 days; remind; then also ask somebody else |

- **Published versions never change.** A task keeps the version it started with, and its shared parts.
- **Publishing needs a second person** when that is switched on; in strict mode it always is.
- In milestone 1 types are files or calls to the API, with the checks of the mock-up (unknown names, example values). The designer is milestone 5.

This is the same as a step of a process later, so milestone 2 uses it as it is.

## A task is a list of events

```mermaid
stateDiagram-v2
    [*] --> Open: created
    Open --> Open: answered, not enough yet
    Open --> Open: handed over, commented, reminded, somebody else asked
    Open --> Decided: enough answers, or one rejection
    Open --> Withdrawn: caller withdrew it
    Open --> Replaced: newer task with the same subject
    Decided --> [*]
    Withdrawn --> [*]
    Replaced --> [*]
```

`Decide(state, command, now) → events` and `Apply(state, event) → state` are plain functions without a database. All rules live there: who may answer, that
one person counts once, deputies, "not who asked".

| Rule | Why |
| --- | --- |
| Whoever asked can't decide, also not as somebody's deputy | Otherwise a deputy is the way around it |
| A person counts once, for themselves or as a deputy | "2 of 5" means two people |
| One rejection ends it | Simple, and right for all four cases. "Most of them" would be a setting later |
| **A newer task with the same type and subject replaces an open one.** The older caller gets the outcome `replaced` | A newer file or build must not be loaded with an old approval |
| The answer names the content that was seen: a hash of the values, the type's version and the parts | The caller can compare it with what it is about to use |

## Where it is stored

Postgres only. One transaction appends the events (if the stream is still at the expected version), updates the lists, and writes the outbox.

```mermaid
erDiagram
    events }o--|| tasks : "make"
    tasks ||--o{ task_people : "asked"
    tasks ||--o{ outbox : "to deliver"
    task_types ||--o{ tasks : "version"
    people ||--o{ deputies : "away"
    events {
        text tenant
        uuid stream "with version: primary key"
        int version
        text type "and its own version"
        timestamptz at
        jsonb by "person, and for whom"
        jsonb data
        bytea hash "strict mode"
    }
    tasks {
        uuid id
        text client "with key: unique"
        text key
        text subject
        text state
        timestamptz next_at "remind or ask somebody else"
    }
    outbox {
        uuid id
        text kind "answer or mail"
        timestamptz next_at
        int attempts
    }
```

- `tasks` and `task_people` can be rebuilt from the events. The events are the truth.
- **Two people at once:** the second append fails, the task is read again and decided again. Nobody sees an error unless their answer is no longer wanted.
- **Names and mail addresses are in `people`,** events hold references. So a person can be erased and the history stays whole.
- Workers for `next_at` and the outbox lock rows and skip locked ones, so several servers can run.
- linq2db and FluentMigrator, as in DotFlow.

## Delivering the answer

| The address says | Then |
| --- | --- |
| `202` or `200` | Delivered |
| `410` | The run is over: noted on the task, "nobody was waiting any more" |
| `404`, `400` | Given up, shown to administrators |
| Anything else, or nothing | Again after 5 seconds, then twice as long each time up to an hour, for 7 days. Then as above |

- **Only to allowed addresses.** The administrator lists the beginnings that may be used. Otherwise a caller could make the server call anything.
- The address is a secret: stored encrypted, never shown, not in events or logs.
- Delivery can repeat, and DotFlow takes the first answer only.

## Who may do what

| | How |
| --- | --- |
| **People** | Any OpenID Connect provider, or built-in accounts. Groups come from the provider or are kept here |
| **First start** | No default password: a one-time link to create the first administrator is written to the log |
| **Systems** | A key per system, stored as a hash. It may create tasks of the types it is allowed to, and see its own |
| **Reading a task** | Those asked, their deputies, who asked, administrators, auditors. Others get `404` |
| **Audit off or on** | The history is always written. Strict mode adds: hash chain, sign in again to decide, a second person to publish |

There is no anonymous mode.

## Pages

Those of the mock-up: inbox (only you, your groups, done), task, absence, and for administrators types and failed deliveries. Blazor, usable by keyboard and on a
phone. The e-mail has the summary and a link; deciding needs signing in.

## When something fails

| What | Result |
| --- | --- |
| The caller sends the task twice | One task, the second call gets the first one's |
| The same key with other values | `409` |
| The server dies after the answer is saved | The outbox delivers it after the restart |
| The server dies after delivering, before noting it | It is delivered again; DotFlow ignores it |
| DotFlow is down | Tried again for 7 days |
| The mail server is down | Tried again; the inbox shows the task anyway |
| The template can't be shown | The task lists its values plainly and can be decided |
| Everybody asked is away without a deputy | Late: somebody else is asked. The type's check warns when nobody is named |

## Steps

| Step | What | Done when |
| :-: | --- | --- |
| **S1** ✅ | Templates in .NET ([Processes.Templates](../../../process/README.md)) | The browser's examples pass, and 60,000 random templates give the same as in the browser |
| S2 | Core: task types, commands, events, rules. No database | Every rule above has a test; old event versions can be read |
| S3 | Store: events, lists, outbox, timers | Contract tests on real Postgres; 20 people answer at once and exactly the right number counts; killed between any two steps, nothing is lost |
| S4 | API: tasks, types, keys for systems | A second call with the same key makes no second task |
| S5 | Workers: answers, mails, reminders | DotFlow in a test gets each answer, also when either side is killed |
| S6 | Sign-in: OpenID Connect and built-in accounts | No route without a rule, checked by a test as in DotFlow |
| S7 | Pages | The mock-up's tasks 1, 2 and 6 can be done, by keyboard too |
| S8 | One command, with cases 1 and 2 as examples; user docs | Somebody new approves an import within ten minutes |

After S5 it can be used without pages, through the API. Each step is a pull request of its own.

## Not in this milestone

Requests with several steps, forms, sending back, guests, the designer, chat, answering by mail, statistics, and managing tenants (the column is there).

## Decisions needed

| # | Question | Suggested answer |
| --- | --- | --- |
| Q1 | Does the caller name a **type** kept here, or send people and page with each task? | A type. Who decides then belongs to the business and not to a workflow, and is versioned |
| Q2 | Built-in accounts besides OpenID Connect? | Yes, or trying it out needs an identity provider first |
| Q3 | Postgres only? | Yes. DotFlow can go on using SQLite beside it |
| Q4 | Does a newer task with the same subject replace an open one? | Yes, if the caller gives a subject |
| Q5 | What is it called? | `Processes` for now in code. A real name before the first release |
