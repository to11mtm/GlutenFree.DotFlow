# Plan 12, milestone 1: the task service

**Status:** accepted with changes by the owner, 2026-12-27 (see [Decisions](#decisions)). S1 (templates), S2 (rules), S3 (store), S4 (API), S5 (workers), S6 (sign-in), S7 (pages) and S8 (start with one command) are built. It proves [cases 1 and 2](12a-cases-and-products.md#the-cases), import and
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
| Who | People and groups, or a value the caller sends, such as the manager of whoever asked |
| How many | One, all, or 2 of them; "not who asked" |
| Outcomes | `approve` "Load {{rows}} rows"; `reject` "Refuse the file", needs a reason |
| When | Due after 2 days; remind; then also ask somebody else |
| After a rejection | [End it, or something else](#after-a-rejection) |
| Others about the same subject | [Newest only, in order, …](#several-about-the-same-subject) |
| Looking up again who decides | [When asked, or every so often](#who-decides-can-change) |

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
    Open --> Open: rejected, others are asked
    Open --> Open: looked up again who decides
    Open --> Decided: enough agreed, or rejected
    Open --> Withdrawn: caller withdrew it
    Open --> Replaced: newer task about the same subject
    [*] --> Queued: an earlier one is open
    Queued --> Open: its turn
    Queued --> Withdrawn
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
| **One rejection ends it,** unless the type says otherwise. Who, when and why is always kept | See [below](#after-a-rejection) |
| The answer names the content that was seen: a hash of the values, the template and its parts | The caller can compare it with what it is about to use |

### After a rejection

| Setting | What happens | For |
| --- | --- | --- |
| **End it** (default) | Decided: rejected | Most tasks |
| End it as … | Decided with another outcome, such as `manual-review` | The caller takes another way: DotFlow follows that branch |
| Ask others | A new round with other people, their own number and time. Several levels are possible; the last one's rejection ends it | Escalation |
| Keep asking | The others can still agree. It ends when that is impossible | "Most of them" |

- Approvals of an earlier round stay in the history and don't count in the next one: the others decide afresh.
- Nobody decides twice, also not on a higher level. The check of the type says so when somebody is named on two levels.
- Further ways, such as starting another task or a DotFlow workflow, need no new rule: "end it as …" lets the caller do it.

### Who decides can change

A task can be open for weeks. Meanwhile somebody leaves, a team takes over, or the rule itself changes.

**Groups are always current:** who belongs to one is looked up when somebody acts. For everything else there is a **refresh**. It takes the newest
published version of the type and uses its people, numbers and "ask when late".

| It is triggered by | How |
| --- | --- |
| A person | A button for administrators, owners of the type and whoever asked |
| The caller | `POST /tasks/{id}/refresh`, with new values if people come from them |
| A new version of the type | When publishing, "also use it for open tasks" |
| Time | `refreshEvery` in the type, such as every 7 days |
| Somebody leaves | Their account is switched off: all tasks that name them |

- **Only who decides changes, never what.** The page, the values, the possible answers and what follows a rejection stay as they were when others decided.
- **Answers that were given stay valid.** They were allowed when they were given. A type can ask for them to be checked again (`recheckAnswers`); then
  answers of people who aren't asked any more stop counting.
- If fewer have to agree than before, the answers that are there can be enough. Then it is decided at once.
- What was looked up, when, why, by whom and what changed is an event. After an escalation, the level that is open is refreshed.
- **A task that nobody can decide any more** is shown to administrators as stuck.

### Several about the same subject

"The newer one wins" is right for a price list and wrong for database changes. So **the type has to say it**. A caller that sends a subject to a type that
doesn't say gets an error, because a guess could load an old file or skip a step.

| Rule | What happens to a second one | For |
| --- | --- | --- |
| Newest only | It replaces an open one; that one's caller gets `replaced` | Imports, builds |
| In order | It waits, and opens when the one before it is over. Its time starts then | Database changes, bookings |
| One at a time | It is refused with `409` | Something that must not pile up |
| Side by side | Nothing | Purchase requests from one person |

What was checked for sense:

| What could happen | What it does |
| --- | --- |
| Messages overtake each other, so an old file arrives after a newer one | The caller can send `order`, a number that grows. An older one never replaces a newer one, open or decided. Without it, the order of arrival counts |
| In order, number 2 arrives when 3 is open or decided | Refused (`409`): its turn is over, and running it now would be wrong |
| In order, number 2 never arrives | Not noticed: nobody knows that it exists. Number 3 goes on |
| The first one is approved, but its work still runs when the second is decided | `waitForTheWork`: the next one opens only when the caller says `POST /tasks/{id}/finished`. An administrator can say it too |
| The first one is rejected | The next goes on. `stopAfterRejection`: those waiting are withdrawn, when they build on it |
| A newer one arrives while somebody decides about the older | One of the two is first, never both: the subject is locked while a task about it is created or ends |
| A decision was made already | It stays. A newer task never changes one |

## Where it is stored

Postgres, or [SQLite to try it](#sqlite). One transaction locks the task, appends the events, updates the lists, and writes the outbox.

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
        text kind "answer, mail or mail-to"
        timestamptz next_at
        int attempts
    }
```

- `tasks` and `task_people` can be rebuilt from the events. The events are the truth.
- **Two people at once:** the second waits for the first and then sees what they did. *(The first design let the second one fail and try again. With many people at
  once that is more work for the same result.)* Nobody sees an error unless their answer is no longer wanted.
- **Names and mail addresses are in `people`,** events hold references. So a person can be erased and the history stays whole.
- Workers for `next_at` and the outbox lock rows and skip locked ones, so several servers can run.
- linq2db and FluentMigrator, as in DotFlow.

### SQLite

The first design said Postgres only, to avoid building and testing everything twice. Nothing in the design *needs* Postgres, and for trying it out a file is much
better than a server. So SQLite is supported **for tests, demos and one small server**:

| | Postgres | SQLite |
| --- | --- | --- |
| Several servers | Yes | No |
| Two write at once | Different tasks don't wait for each other | One after the other for the whole file |
| Workers | Lock rows and skip locked ones | One worker |
| Backup, looking into it | The usual tools | Copy the file while it is stopped |

It costs running the contract tests on both. To keep it small, the store uses only what both have: JSON is kept as text and times as numbers, so there is **one** set
of migrations, and one class knows which database it is. The log says at the start that it isn't meant for more than one server.

## Delivering the answer

| The address says | Then |
| --- | --- |
| `202` or `200` | Delivered |
| `410` | The run is over: noted on the task, "nobody was waiting any more" |
| `404`, `400`, any other `3xx` or `4xx` | Given up, shown to administrators |
| `408`, `429`, `5xx`, or nothing | Again after 5 seconds, then twice as long each time up to an hour, for 7 days. Then as above |

- **Only to allowed addresses.** The administrator lists the beginnings that may be used. Otherwise a caller could make the server call anything.
- The address is a secret: stored encrypted, never shown, not in events or logs.
- Delivery can repeat, and DotFlow takes the first answer only.

## Who may do what

| | How |
| --- | --- |
| **People** | See [sign-in](#sign-in) |
| **First start** | With built-in accounts there is no default password: a one-time link to create the first administrator is written to the log |
| **Systems** | A key per system, stored as a hash. It may create tasks of the types it is allowed to, and see its own |
| **Reading a task** | Those asked, their deputies, who asked, administrators, auditors. Others get `404` |
| **Audit off or on** | The history is always written. Strict mode adds: hash chain, sign in again to decide, a second person to publish |

### Sign-in

All of these, and several at the same time, except "none" beside another one. How it was built: [sign-in.md](../../../process/sign-in.md)

| Kind | How | Groups |
| --- | --- | --- |
| **None** | Everybody chooses who they are from a list | Kept here |
| **Built-in accounts** | Name and password, stored as a hash | Kept here |
| **Active Directory** | Windows sign-in (Kerberos), for servers in the domain | The directory's groups, by their fixed id |
| **SSO** | OpenID Connect: Entra ID, Keycloak, Okta, Google and others. SAML through one of them | From the token, or asked from the provider when there are too many for it |

- **Groups are assigned in the settings:** "AD group *Release Approvers* may decide `release-approval`", "group *IT Admins* are administrators".
- **None is for trying it out and closed test networks.** It has to be switched on by name, is never the default, and shows a banner. Every answer is
  stored as *not verified*, and strict mode can't be switched on with it. Unless it is allowed explicitly, it only answers on the computer itself.
- Whether somebody was verified is part of each answer, so a later change of the sign-in doesn't make old answers look better than they were.
- People keep their identity as provider and id. Somebody who moves from a built-in account to SSO is linked by an administrator, which is an event too. *(Not built yet.)*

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
| Everybody asked is away without a deputy | Late: somebody else is asked |
| Somebody who has to decide left the company | A refresh; until then the task shows as stuck or late |

## Steps

| Step | What | Done when |
| :-: | --- | --- |
| **S1** ✅ | Templates in .NET ([Processes.Templates](../../../process/README.md)) | The browser's examples pass, and 60,000 random templates give the same as in the browser |
| **S2** ✅ | Core: commands, events and all rules above ([Processes.Core](../../../process/README.md)). No database | 10,000 random tasks keep every promise; breaking any of 16 rules is noticed; stored events are read |
| **S3** ✅ | Store: events, lists, outbox, timers, on Postgres and SQLite ([how it works](../../../process/store.md)) | The same contract tests on both; 20 people answer at once and exactly the right number counts; killed between any two steps, nothing is lost |
| **S4** ✅ | API: tasks, types, refresh, keys for systems, and what people do ([how to use it](../../../process/api.md)) | No route without a rule, checked by a test. A second call with the same key makes no second task |
| **S5** ✅ | Workers: answers, mails, reminders ([how they work](../../../process/work.md)) | DotFlow in a test gets each answer, also when either side is killed |
| **S6** ✅ | [Sign-in](../../../process/sign-in.md), and who stands in for whom: none, built-in accounts, OpenID Connect; then Active Directory | No route without a rule, checked by a test as in DotFlow |
| **S7** ✅ | [Pages](../../../process/pages.md) | The mock-up's tasks 1, 2 and 6 can be done, by keyboard too |
| **S8** ✅ | [One command](../../../process/start.md) without Docker (SQLite) and one with it (Postgres), with cases 1 and 2 as examples; user docs | Somebody new approves an import within ten minutes |

Each step is a pull request of its own.

## Not in this milestone

Requests with several steps, forms, sending back, guests, the designer, chat, answering by mail, statistics, and managing tenants (the column is there).

## Decisions

By the owner, 2026-12-27.

| # | Question | Decision |
| --- | --- | --- |
| Q1 | Does the caller name a type kept here? | Yes, and who decides must be refreshable for long-running work, with ways to trigger it |
| Q2 | Which sign-in? | All: none, AD groups, built-in accounts, SSO |
| Q3 | Postgres only? | No: SQLite too, at least for tests and demos |
| Q4 | Does a newer task about the same subject replace an open one? | That depends: some have to be processed in order. So the type says it, and the ways it can go wrong were checked |
| Q5 | What does a rejection do? | It ends the task by default, with everything logged. A type can choose something else, such as an escalation |
| Q6 | What is it called? | Open. `Processes` in code until the first release |
