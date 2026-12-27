# W6: other systems answer a wait

A workflow can now make an address for one of its waits, send it to whoever decides, and go on with the answer. The designer offers the
workflow's waits to choose from, and the monitor shows what a run waits for and until when. This completes
[plan 14](../plans/14-durable-wait.md).

## How it works

```mermaid
sequenceDiagram
    participant R as Run
    participant O as Other system
    participant E as POST /signals/{token}
    participant D as Store
    R->>R: builtin.signal-address makes the address
    R->>O: sends it, with whatever has to be decided
    R->>D: only the wait is left: stored, out of memory
    Note over R,D: minutes or weeks, restarts, upgrades
    O->>E: POST {"approved": true}
    E->>D: keep the answer, if it is the first and in time
    E-->>O: 202
    E->>R: there is an answer (only to be quick)
    R->>D: how did the wait end?
    D-->>R: answered: goes on through "received"
```

The endpoint only stores the answer. If its message to the run is lost, the scan that runs every 5 seconds finds the answer.

| The answer | Response |
| --- | --- |
| Is the first one, also when the run hasn't reached the wait yet | `202` |
| Comes when there already is one | `200`; the first one stays |
| Comes after the deadline, or the run is over | `410` |
| Has a token that this server can't read | `404` |
| Isn't JSON, or is JSON that a run couldn't use | `400`; a better one can still be sent |
| Is longer than 1 MB | `413` |
| Couldn't be stored | `503`; send it again |

- **Only `POST` answers.** Mail programs and chat tools open links to preview them. `GET` gets `405` and changes nothing.
- **An empty body is an answer too**, with the value `null`.
- **What a run couldn't use:** the same name twice in an object, text that isn't Unicode or contains U+0000, numbers that are too large, more
  than 32 levels.

## The address

`{Signals:PublicUrl}/api/v1/signals/{token}`

- **The token is the run and the node**, encrypted and signed with Data Protection. Nothing is stored for it, nobody can guess it, and
  it is good for one wait of one run.
- **Who has it can answer, without signing in.** So it is hidden like a secret in the history, live events and the engine's logs.

```mermaid
flowchart LR
    T["Text on its way to history,<br/>events or logs"] --> Q{"Does the workflow<br/>make addresses?"}
    Q -- no --> K[As before]
    Q -- yes --> F["Whatever looks like a token<br/>is replaced: signals/••••••"]
```

Tokens are recognized by their form, not remembered. So it works the same after another server continued the run.

**What this doesn't hide:**

- An address that a workflow writes to a stored variable. That is kept as it is, like other secrets there.
- An address that is given to another workflow, for example as an input. That workflow doesn't know that it is one.
- The access log of a proxy in front of the server, and ASP.NET's own request log, which is off by default (`Microsoft.AspNetCore`:
  `Warning`).

## Setting it up

```json
"Signals": { "PublicUrl": "https://flow.example.com" }
```

It is the address at which the other systems reach the server; it can have a path. Without it, the node that makes addresses fails and
names the setting. A wrong value stops the server at the start.

**Data Protection keys:** if they are lost, addresses that were already sent get `404`. In a cluster all servers share the keys.

## Sending the address

| With | How |
| --- | --- |
| A script | `await workflow.httpPost('https://…', { answerAt: input.input })`, with "Allow Network" |
| An HTTP request | In the URL: `https://…?answer={{address.address}}` |

**The body and headers of the HTTP Request node don't fill in `{{…}}`**, although its page says so. That is older than this step, and
changing it would change workflows whose body contains such text, so it isn't part of it. A URL can end up in logs, so prefer the script.

## What changed

| Area | Change |
| --- | --- |
| Modules | `builtin.signal-address`, with the setting `for`: the wait. The validator refuses anything that isn't a wait of the workflow (`MA007`) |
| API | `POST /api/v1/signals/{token}`. A waiting run's `detail` has `waits` with `nodeId`, `since` and `deadline`, and its status shows the waiting nodes |
| Live events | `NodeWaiting`, `ExecutionWaiting`, `ExecutionContinued`. Older clients ignore them |
| Designer | The setting offers the workflow's waits by name. A copied address answers the copied wait |
| Monitor | Waiting runs stay in the live list, can be cancelled, and can be filtered. The detail page shows what they wait for |
| Store | `IRunWaitStore.ListOpenAsync` |
| Configuration | `Signals:PublicUrl` |
| Database | None |

**Fixed along the way:** an answer that can't be read as JSON values (such as the same name twice) would have stopped the run's executor
with an exception. Now the run fails and says so. The endpoint doesn't let such an answer in.

## Where to look

- [SignalAddressModule.cs](../../../Workflow.Modules/Builtin/Flow/SignalAddressModule.cs),
  [SignalAddresses.cs](../../../Workflow.Api/Execution/SignalAddresses.cs),
  [SignalEndpoints.cs](../../../Workflow.Api/V1/SignalEndpoints.cs),
  [SecretRedactor.cs](../../../Workflow.Engine/Actors/SecretRedactor.cs)
- [SignalApiTests.cs](../../../Workflow.Tests/Api/V1/SignalApiTests.cs): the whole way, with another server that gets the address
