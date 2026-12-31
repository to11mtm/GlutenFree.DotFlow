# T1: who may answer a wait

A waiting run can be listed and answered through the API, signed in, and from the monitor. A wait can name a **type**, such as
`refund-approval`, and an administrator says for each type who may answer. The database enforces that. This is the first step of
[plan 15](../plans/15-answer-triggers.md) after T0.

## How it works

```mermaid
flowchart LR
    ADR["Secret address<br/>POST /signals/{token}"] -->|"way: address"| SVC
    API["API, signed in<br/>POST /waits/{run}/{node}/answer"] -->|"way: api,<br/>caller and roles"| SVC
    MON[Answer button] --> API
    SVC["Answer service<br/>usable? encrypt"] --> TX
    subgraph TX [One transaction]
        L[Lock the run] --> R["Read the wait's type<br/>as it is now"] --> C{Allowed?}
        C -- yes --> S["Store the answer,<br/>and who gave it"]
    end
    C -- no --> N["403<br/>the wait stays open"]
    S --> W[Wake the run]
```

There is one way in, `WaitAnswerService`. It passes on who answers and how, and `IRunWaitStore.SignalAsync` decides. So no endpoint can
forget the check, and neither can a later one.

## Who may answer

| The wait's type | Through the API | At the secret address |
| --- | --- | --- |
| None | `Responder`, `Admin` | Whoever has it, as before |
| Names nobody | `Responder`, `Admin` | Whoever has it, unless the type turns it off |
| Names roles or callers | **Only those.** Not `Responder`, and not `Admin` either | Off, unless the type allows it |
| Doesn't exist (any more) | Nobody | Nobody |

- **The rule at the moment of the answer counts.** Somebody who lost the role can't answer; a new colleague can.
- **Roles and callers are compared exactly**, upper and lower case included. A role is any name that an API key or a JWT carries.
- **A type that doesn't exist lets nobody in.** Otherwise a typing error, or deleting a type, would open its waits to everybody.
- **With `Api:Auth:Require` off** nobody knows who is calling. A type that names somebody can't be answered through the API there, and the
  reply says why. Other waits can be answered by anybody.
- **`onBehalfOf`** needs the role `Delegate`. It is kept with the answer and gives no rights: the rule is checked for the caller.

`answeredBy`, a new output of the wait, says who it was, and so does the history:
`{ "way": "api", "caller": "portal", "verified": true, "onBehalfOf": "ben" }`, or only `{ "way": "address" }`. It is empty when a server of an
older version took the answer. `verified` is `false` when nobody has to sign in.

## The type is known before anybody can answer

An answer can come before the run gets to its wait. So the type is stored first, by whoever makes the wait answerable:

```mermaid
sequenceDiagram
    participant A as Signal address node
    participant D as Store
    participant O as Other system
    participant W as Wait node
    A->>D: node "approval" will wait for refund-approval
    A->>O: here is the address
    O->>D: an early answer: checked against the type
    W->>D: how does it stand? (since, deadline, type)
    D-->>W: open, or the early answer
```

- **Through the API** a wait can be answered once the store knows it: when the run waits, or when its address was made. Before that the
  reply is `404`.
- **The wait's first question to the store** carries its start, deadline and type. So a run is listed as soon as it waits, also while a
  branch beside it works, and it costs no additional call.
- **The checkpoint format is the same.** The type is read from the workflow itself, which is in the checkpoint. That is why it is a plain name
  and can't be `{{…}}`.

## Types

| | Server's settings | UI and API |
| --- | --- | --- |
| Where | `Waits:Types` | Settings → Wait types, or `/api/v1/wait-types` |
| Who | Whoever installs the server | `Admin` |
| Counts | From the next start | At once, on every server |
| In the UI | Locked | Editable |

```json
"Waits": {
  "Types": {
    "refund-approval": { "DisplayName": "Refunds", "Roles": ["RefundApprover"], "Callers": ["portal"], "Ways": ["api"] }
  }
}
```

- **Without `Ways`:** `api` if somebody is named, otherwise `api` and `address`.
- **At the start, the settings are written to the table**, and types that are no longer in them are deleted. If both have a name, the settings
  win and replace what was saved. A type that can't work stops the start.
- **In a cluster, give all servers the same types.** The server that starts last decides.
- **Every change is in the audit log**, before it is made: `wait-type.save` and `wait-type.delete`, with the rules before and after.

```mermaid
flowchart TD
    C[Change or delete a type] --> L{From the settings?}
    L -- yes --> X[409: change it there]
    L -- no --> R{"Other rules, and<br/>open waits use it?"}
    R -- no --> A
    R -- yes --> Q{Confirmed?}
    Q -- no --> W["409 with the number of waits;<br/>the UI asks"]
    Q -- yes --> A[Audit log, then the change]
```

## Checks of a workflow

| | When it is saved | When it runs |
| --- | --- | --- |
| An address for a type that takes none (`MA008`) | Error | Error |
| A type that doesn't exist (`MA009`) | Warning | Error |
| A type that isn't a name | Warning | Error |

Both can still change while a run waits. Then the store's check counts.

## What is stored

Migration 18 for SQLite, 17 for Postgres, 3 for SQL Server.

| Table | New |
| --- | --- |
| `run_waits` | `wait_type`, `answered_by` (JSON) |
| `wait_types` | The type: name, display name, whether it is from the settings |
| `wait_type_responders` | Who may answer: kind (`role` or `caller`) and value |
| `wait_type_ways` | The ways, as text. Later ones will have names such as `source:payments` |

**Locks:** an answer locks the run, then its type for reading. A change locks only the type and never waits for a run, so the two can't block
each other for good. An answer that is being stored while the type changes is checked against the type before or after, never a mix. SQLite has one writer at a time, so it needs no
lock for the type.

## Upgrading

- **Runs that wait now go on**, and their addresses work. Their waits have no type.
- **Upgrade every server before using types.** An older one doesn't check them.
- **Third-party modules that call `ISignalAddresses`:** `Create` is now `CreateAsync` and wants the wait's type
  (`ModuleExecutionContext.WaitTypes`).
- **The role `Responder`** can list and answer, and nothing else. It can't read runs, so it is for user interfaces of your own; the monitor needs
  `Viewer` too.

Fixed on the way: checking a workflow whose address node named no wait yet ended with `500`, and the page of a run could show *Running* for a run
that had ended.

## Tests that prove it

| Test | What it shows |
| --- | --- |
| `RunWaitStoreContract.Types.cs`, on SQLite, Postgres and SQL Server | Refused by the store and the wait stays open; a role taken away; a type changed or deleted; address and API at once; the list shows exactly the waits that the check allows; old databases |
| `ATypeCannotChange_UntilTheAnswerThatWasCheckedAgainstIt_IsStored`, on Postgres and SQL Server | An answer that has been checked but not stored yet is held up; a change of its type then waits for it, and counts for the next answer |
| `WaitApiTests` | The same through the API, `Responder` can do nothing else, early answers, confirmations, audit log, settings |
| `WaitNodeTests` | The type survives when a server dies before the store heard of the wait |
