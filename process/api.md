# The API

Systems ask for decisions, people decide. The rules are in [Processes.Core](README.md), how it is stored in [store.md](store.md).

People use the [pages](pages.md), which go through the same rules. How they sign in is in [sign-in.md](sign-in.md). How answers, mails and reminders are sent is in [work.md](work.md).

```mermaid
sequenceDiagram
    participant S as System, such as DotFlow
    participant A as API
    participant P as Person
    S->>A: POST /api/v1/tasks (type, key, values)
    A-->>S: 201 with id and fingerprint
    P->>A: GET /api/v1/me/inbox
    P->>A: GET /api/v1/me/tasks/{id}
    A-->>P: page, buttons, fingerprint
    P->>A: POST …/answer (outcome, fingerprint)
    A-->>P: the task as it is now
    A->>S: POST answerTo: outcome, who, why
```

## Try it

The quickest way is `demo`: [Start here](start.md). By hand:

```powershell
$env:Types__Folder = "$PWD/process/examples/types"
```

```powershell
dotnet run --project process/Processes.Api -- system add dotflow
```

shows a key, once. Then start the server:

```powershell
dotnet run --project process/Processes.Api -- --urls http://localhost:5080
```

```powershell
Invoke-RestMethod http://localhost:5080/api/v1/types -Headers @{ Authorization = "Bearer prk_…" }
```

## Systems

`Authorization: Bearer prk_…`. The key is kept as a hash only. A system can be limited to some types (`--types a,b`), may publish types only with `--may-publish`, and sees only
its own tasks. `system add` with the same name makes a new key, and the old one stops working.

| Route | What |
| --- | --- |
| `POST /api/v1/tasks` | Asks for a decision |
| `GET /api/v1/tasks/{id}` | Where it is, the outcome, what happened |
| `POST /api/v1/tasks/{id}/withdraw` | It isn't needed any more: `{ "text": "The run was cancelled" }` |
| `POST /api/v1/tasks/{id}/finished` | The work that was approved is done, so the next one about the subject can start |
| `POST /api/v1/tasks/{id}/refresh` | Looks up again who decides. With `values`, if they say who |
| `GET /api/v1/types`, `/types/{name}?version=2` | The task types |
| `POST /api/v1/types/check` | Checks a type without publishing it |
| `PUT /api/v1/types/{name}` | Publishes it. `useForOpenTasks`: open tasks get the new people |

```json
{
  "type": "import-approval", "key": "run-7f3a/approve",
  "subject": "prices", "order": 18, "askedBy": "local:sam", "correlationId": "import-2027-01-14",
  "answerTo": "https://dotflow.example/api/v1/signals/…",
  "values": { "rows": 4212, "file": "prices.csv" }
}
```

- **`key`** is the caller's own name for it. The same call again gives the same task with `200`; the same key with something else gives `409`.
- **`subject`** needs a type that says what to do with several about the same. **`order`** is a number that grows, so that an old call that arrives late doesn't replace a newer one.
- **`answerTo`** has to begin with an address of `Answers:Allowed`. It is stored encrypted and never shown.
- **`content`** in the answer is the fingerprint of what people see. The outcome has it too, so the caller can check that it uses what was approved.
- **`problems`** says what the page couldn't show, such as a missing value. The task is there and can be decided all the same.

## People

| Route | What |
| --- | --- |
| `GET /api/v1/me/inbox`, `/inbox/count` | What waits for them, the most urgent first |
| `GET /api/v1/me/asked`, `/me/answered` | What they asked for, what they answered |
| `GET /api/v1/me/tasks/{id}` | The page as blocks, the buttons, why they can't answer, what happened |
| `POST /api/v1/me/tasks/{id}/answer` | `{ "outcome": "approve", "content": "sha256:…", "comment": "…", "onBehalfOf": "local:tom" }` |
| `POST /api/v1/me/tasks/{id}/comments` | `{ "text": "…" }` |
| `POST /api/v1/me/tasks/{id}/hand-over` | `{ "to": "local:tom" }` |
| `POST /api/v1/me/tasks/{id}/refresh` | Looks up again who decides. For whoever asked |

- **`answers` are the buttons to show,** and there are no others. The server found them by trying each answer with the rules, so a page never has to guess.
- **An answer names what was seen.** With another `content` it is refused: load the task again.
- Lists have at most 200 tasks. `next` of one is `after` of the following.
- Somebody who isn't asked, didn't ask and had no part gets `404`: not even that there is a task.

## Administrators

| Route | What |
| --- | --- |
| `GET /api/v1/admin/stuck` | Tasks that nobody can decide |
| `GET /api/v1/admin/undelivered`, `POST /api/v1/admin/undelivered/{id}/again` | Answers and mails that were given up; tries one again, as long as a new one |
| `/api/v1/admin/people` | [People](sign-in.md#routes) |

## When something is refused

Always the same form (RFC 9457) with a `code` for programs and a `detail` for people:

```json
{ "status": 409, "code": "alreadyAnswered", "detail": "You answered already. Each person counts once." }
```

| Status | Codes |
| --- | --- |
| `429` | Too many tries to sign in |
| `400` | `invalid`: the request can't be read. **A field that is spelled wrong is an error:** ignoring `subjekt` would let an old file replace a new one |
| `401`, `403` | Not signed in; or not allowed: `notAsked`, `isTheAsker` |
| `404` | `notFound`, also for what somebody may not know about |
| `409` | `keyInUse`, `subjectInUse`, `tooLate`, `ended`, `queued`, `alreadyAnswered` |
| `422` | `invalid`, `unknownType`, `addressNotAllowed`, `subjectRuleMissing`, `reasonMissing`, `unknownOutcome`, `typeNotUsable` |

## Task types

A folder that can be kept in Git. See [examples/types](examples/types).

```text
types/
  import-approval/type.json        who decides, answers, what follows
  import-approval/page.template    what people see
  parts/budget.template            shared parts
```

```json
{
  "name": "import-approval", "title": "Import approval",
  "who": { "groups": ["ad:data-owners"], "people": ["local:anna"], "fromValue": "manager" },
  "need": 1, "within": "2d", "notTheAsker": true,
  "answers": [{ "key": "approve", "text": "Load {{rows | number}} rows", "agrees": true },
              { "key": "reject", "text": "Refuse the file", "agrees": false, "needsReason": true }],
  "afterRejection": { "do": "end" },
  "whenLate": { "alsoAsk": { "groups": ["ad:deputies"] }, "remindEvery": "1d" },
  "sameSubject": { "rule": "newest-only" },
  "refreshEvery": "7d",
  "examples": [{ "name": "Many rows", "values": { "rows": 4212 } }]
}
```

| Setting | Values |
| --- | --- |
| `who` | People and groups as `provider:id`; `fromValue`: a value with one person or a list |
| `need` | A number, or `"all"` (people only) |
| `within`, `remindEvery`, `refreshEvery` | `30m`, `12h`, `2d 6h` |
| `afterRejection` | `end`; `end-as` with `outcome`; `ask-others` with `levels`; `keep-asking` |
| `sameSubject.rule` | `newest-only`, `in-order` (with `waitForTheWork`, `stopAfterRejection`), `one-at-a-time`, `side-by-side` |

- Remarks (`//`) are allowed and kept. A setting that is spelled wrong is an error.
- **Before publishing** everything is checked: the page, its parts, the buttons, the rules, and each example. `types check <folder>` does it at the command line, for a pipeline.
- `Types:Folder` is published when the server starts. The same content is the same version. If one is wrong, the server doesn't start.

## Settings

| Setting | What |
| --- | --- |
| `Database:Kind` | `sqlite` (default) or `postgres` |
| `Database:File`, `Database:ConnectionString` | Where. A relative file belongs to the program's folder, for the server and the command line alike |
| `Types:Folder` | Task types to publish at the start |
| `Systems:<name>:Key` | Makes sure that a system can ask with this key, for containers. At least 40 characters, with `prk_` in front |
| `Answers:Allowed:0`, `:1`, … | Where answers may go, such as `https://dotflow.example/api/v1/signals/`. Without it: nowhere |
| `PublicUrl`, `Mail:…`, `Work:…` | See [work.md](work.md#settings) |
| `SignIn:…`, `Groups:…`, `Access:…`, `Proxy:Trusted` | See [sign-in.md](sign-in.md) |

The keys that encrypt addresses are in the same database, so whoever can read the whole database can read the addresses. The encryption keeps them out of lists, logs and copies of single
tables.

## For a new route

It needs a rule from `Access` (`System`, `Publisher`, `Person`, `Administrator`), or has to be named in `EveryRoute_HasARule_AndRefusesStrangers`. Somebody who may not know about a task gets `404` (`VisibleAsync`, `OwnAsync`).
