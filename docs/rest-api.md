# GlutenFree.DotFlow REST API 🌐

The DotFlow host exposes a versioned HTTP API for managing workflow definitions, running
executions, discovering modules, managing variables, and monitoring the engine. All resource
endpoints live under `/api/v1`; feature tooling (webhooks) keeps its established path.

- **Base URL:** `/api/v1`
- **Version header:** every v1 response carries `api-supported-versions: 1.0`
- **Content type:** `application/json`
- **Errors:** RFC 7807 `application/problem+json` (see [Errors](#errors))

---

## Authentication 🔐

Auth is **off by default** (`Api:Auth:Require=false`) so local/dev hosts are anonymous-friendly.
Set `Api:Auth:Require=true` to enforce it. Two schemes are supported.

### API key (`X-API-Key`)

Send your key in the `X-API-Key` header. Keys are configured **hashed at rest** (SHA-256, base64):

```jsonc
// appsettings.json
"Api": {
  "Auth": {
    "Require": true,
    "ApiKeys": [
      { "KeyHash": "<base64 sha-256 of the raw key>", "CallerId": "ci-bot", "Roles": [ "Developer" ] }
    ]
  }
}
```

Generate a hash with the built-in helper (`Workflow.Api.Auth.ApiKeyHasher.Hash("my-raw-key")`).

### Sign-in with an API key (browsers)

A browser can't send headers when it opens a WebSocket, and shouldn't keep a key that never expires. It
exchanges the key for tokens instead:

| Request | Body | Answer |
| --- | --- | --- |
| `POST /api/v1/auth/token` | `{ "apiKey": "…" }` | `200` with the tokens, `401` when the key is unknown |
| `POST /api/v1/auth/refresh` | `{ "refreshToken": "…" }` | `200` with a new pair, `401` when the session has ended: sign in again |

```json
{ "accessToken": "dfs_…", "expiresIn": 900, "refreshToken": "dfs_…", "refreshExpiresIn": 1209600, "tokenType": "Bearer" }
```

Send the access token as `Authorization: Bearer <accessToken>`; it has the caller id and the roles of the key.
For `/hubs/*` it may also be the `access_token` query value. An API key is never accepted in an address.

- `Api:Auth:Session:AccessTokenMinutes` (default 15) and `Api:Auth:Session:RefreshTokenDays` (default 14) set the
  lifetimes. Every refresh starts the days again.
- Removing a key from `Api:Auth:ApiKeys` ends its sessions, and a change of its roles applies to them at once. A hub
  connection that is already open stays open.
- Tokens are not stored, so a single one can't be taken back: signing out in the UI only forgets it there.
- They are encrypted with the Data Protection keys. All servers behind one address must share those
  (`DataProtection:KeyStorage`), and losing them signs everyone out.

### JWT bearer

Send `Authorization: Bearer <token>`. Configure validation under `Api:Auth:Jwt`:

```jsonc
"Api": { "Auth": { "Jwt": {
  "Authority": "https://login.example.com",   // OIDC issuer (optional)
  "Issuer":   "https://login.example.com",
  "Audience": "dotflow-api",
  "SigningKey": "<symmetric key for self/test-issued tokens>"
} } }
```

### Roles & policies

| Policy             | Roles allowed                     | Applied to                                   |
| ------------------ | --------------------------------- | -------------------------------------------- |
| `WorkflowRead`     | Admin, Developer, Viewer          | GET workflows/executions/modules/variables, webhooks, database connections (masked) and table catalogs |
| `WorkflowWrite`    | Admin, Developer                  | POST/PUT workflows, PUT/DELETE variables (workflow/execution scope), changing webhooks, database connections and table catalogs, all LINQ and transform script tooling |
| `WorkflowExecute`  | Admin, Developer                  | execute / cancel                             |
| `Admin`            | Admin                             | DELETE workflow, PUT/DELETE **global** variables, `?reveal=true` on a database connection |
| `Delegate`         | Delegate                          | `onBehalfOf` when starting a run or answering a wait, in addition to the right to do that |
| `WaitAnswer`       | any, but signed in                | Listing and answering waits. What a caller sees and may answer depends on the [wait's type](#waits-apiv1waits) |

**Open on purpose**, also with `Require=true`:

| Route | Why |
| --- | --- |
| `GET /api/v1/health`, `/health/ready`, `/health/live` | Load balancers have no credential |
| `GET /api/v1/metrics`, `/status` | Monitoring tools. `/status` leaves out details for callers who aren't signed in, see [Monitoring](#monitoring--apiv1health-status-metrics) |
| `POST /api/v1/auth/token`, `/auth/refresh` | How a browser signs in; the key or token in the body is the credential |
| `POST /api/v1/signals/{token}` | The token is the permission |
| `ANY /webhooks/{webhookId}` | Other systems call it; protect it with a signature |
| `/swagger/v1/swagger.json` | API documentation, no data |

Every other route needs a role, except `/waits`, which only needs a sign-in. A test fails when a new route has neither a policy nor a place in that list
(`EndpointAuthorizationTests`).

When auth is disabled every policy is a no-op. The authenticated caller id flows into execution
audit (`TriggeredBy`); an unauthenticated request may still set `X-Caller-Id` for dev.

---

## Pagination & filtering 📄

List endpoints accept `?page=` (1-based) and `?pageSize=` (default 50, max 200) and return:

```json
{ "items": [ ... ], "totalCount": 42, "page": 1, "pageSize": 50, "totalPages": 1 }
```

---

## Errors

All failures return RFC 7807 ProblemDetails, e.g.:

```json
{ "type": "about:blank", "title": "Not Found", "status": 404, "detail": "Workflow '…' was not found." }
```

Validation failures use `422 Unprocessable Entity` with a `errors` map.

---

## Workflows 📋 (`/api/v1/workflows`)

| Method & path                         | Description                                   |
| ------------------------------------- | --------------------------------------------- |
| `GET /workflows`                      | List (filter `?name=`, `?tag=`, paginated)    |
| `GET /workflows/{id}`                 | Get a definition                              |
| `POST /workflows`                     | Create (server assigns id; `422` on invalid)  |
| `POST /workflows/validate`            | Dry-run validate a definition (no persist) → `{ valid, issues[] }`. Consumed by the [visual designer](designer.md)'s save gate. |
| `PUT /workflows/{id}`                 | Update; `409` if it's based on an old `revision`, or its `version` is older than the stored one |
| `GET /workflows/{id}/revisions`       | List the saved revisions, newest first (paginated): number, version label, when, by whom |
| `GET /workflows/{id}/revisions/{n}`   | Get the definition as saved at revision `n`   |
| `DELETE /workflows/{id}`              | Soft-delete (keeps the revisions); `?purge=true` hard-deletes, revisions included |
| `POST /workflows/{id}/restore`        | Restore a soft-deleted workflow               |

```bash
curl -X POST http://localhost:5000/api/v1/workflows \
  -H 'Content-Type: application/json' -H 'X-API-Key: my-key' \
  -d '{ "name": "hello", "version": "1.0.0", "nodes": [ ... ], "connections": [], "variables": {} }'
```

### Revisions

Every save is kept as a **revision**, numbered by the server (1, 2, 3…) and never changed afterwards. `version` is
only a label for people; nothing has to raise it.

- **Saving safely:** `GET` returns the workflow's `revision`. Send it back unchanged with `PUT`. If someone else
  saved in between, you get `409` and nothing changes. The response holds the new revision, for your next save.
  Without `revision` there is no such check, and the last save wins.
- **Restoring an old revision** is an ordinary save: get it, set its `revision` to the *current* one, and `PUT` it.
  Its `version` must not be older than the stored one.
- **Running one:** add `?revision=n` to any of the execute calls. If that revision doesn't exist, you get `404` and
  nothing starts.
- **Runs name their revision:** `workflowRevision` in the execution list and detail. It's `null` for runs from before
  revisions existed.
- **A revision doesn't pin everything:** module versions (unless the step pins one), script libraries, stored variables
  and database connections are always the ones in use when the run happens.
- **Every built-in store keeps them:** SQLite, Postgres, SQL Server and NATS (server 2.10 or later). In NATS, don't let an older DotFlow
  version write to the same bucket: it would show revisions as workflows and drop the numbers.

## Audit log (`/api/v1/audit`)

`GET /audit` lists who changed which workflow and who cancelled which run, newest first. Admin only, and read-only: the
API can't change or delete rows.

| Filter | Meaning |
| --- | --- |
| `actor`, `action`, `targetType`, `targetId`, `correlationId` | Exact match |
| `from`, `to` | Time range, inclusive |
| `page`, `pageSize` | Paging |

- **Actions:** `workflow.create`, `.save`, `.delete`, `.restore`, `.purge`, `run.cancel`, and `wait-type.save` and `.delete`. Starts are on the run itself
  (`triggeredBy`). Changes to other settings, variables, connections and modules aren't in this log.
- **`actorVerified`** is `false` when the caller wasn't signed in. The name is then only what the caller claimed in
  `X-Caller-Id`, or `system`.
- **`X-Correlation-Id`** on a request is stored with its row (up to 200 characters), so you can find it again.
- **A change without its audit row doesn't happen.** For a cancel, the row says that someone asked; the run record says how
  the run ended.
- **Rows survive a purge**, with the workflow's name and version but never its definition.
- **SQLite, Postgres and SQL Server only.** With workflows stored in NATS there is no audit log, and this returns `400`.
- It isn't tamper-proof: someone with access to the database can change it.

## Executions ⚡ (`/api/v1/workflows/{id}/execute`, `/api/v1/executions`)

| Method & path                                   | Description                                                |
| ----------------------------------------------- | ---------------------------------------------------------- |
| `POST /workflows/{id}/execute`                  | Start; `202` + `{ executionId }` + `Location`              |
| `POST /workflows/{id}/execute/sync?timeoutSeconds=` | Start & wait; `200` final status, `202` + poll URL on timeout |
| `POST /workflows/execute/{name}?version=`       | Start by name (newest active, optional version pin)        |
| …`?revision=n` on any of the three              | Run that saved [revision](#revisions) instead of the current one |
| `GET /executions/{executionId}`                 | Status (state/progress/node states/error/outputs/outputsSaved) |
| `POST /executions/{executionId}/cancel`         | Cancel a running execution                                 |
| `GET /executions?workflowId=&correlationId=&status=&from=&to=` | List runs of a workflow, or with a correlation id, or both (paginated) |

The execution lifecycle states are `Pending → Running → (Completed | Failed | Cancelled)`. A run with nothing but waits left is
`Waiting` and goes back to `Running` when one of them is over.

- **`Pending`** means accepted, but no step has run yet. You can see it right after a start, and you can cancel such a run.
- **A refused start** (for example an invalid workflow) is in the history as a `Failed` run with the reason.
- **`outputs`** are the results of a `Completed` run: the outputs of its last nodes, named `{nodeId}.{port}`. Values of secret
  variables are masked. Failed and cancelled runs have none; look at their nodes.
- **`outputsSaved: false`** on a completed run means that its result was not saved: a value couldn't be stored, or the run is
  from before results were saved. Right after the end it can also mean that the result isn't written yet; ask again. A run without results has `outputs: {}` and `outputsSaved: true`.
- **`503` on a start** means that the run couldn't be recorded or no server could take it in time. It didn't run; try again later.
  With an [`Idempotency-Key`](#repeating-a-start-safely) a repeated request continues the same run, which can also have started in
  the meantime; without a key it is a new run. (A webhook answers `500` instead.)
- **`correlationId`** and **`onBehalfOf`** in the body of a start (up to 200 characters each) are kept with the run and shown in its
  detail. DotFlow never interprets them. `onBehalfOf` names the person a calling system acts for; it gives no rights,
  `triggeredBy` stays the system, and with authentication on the caller needs the role `Delegate`.
- **`callback`** in the body names an endpoint that is [told when the run ends](#being-told-when-a-run-ends).
- **`triggeredBy`** is the caller, or `webhook:{id}` for a webhook.
- **After a crash** of a server without clustering, its unfinished runs are marked `Failed` when it is back, up to a minute after
  the start (`RunCleanup:HostLeaseSeconds`, default 60). A run that is `Pending` for 5 minutes is marked `Failed` as never started
  (`RunCleanup:PendingLimitSeconds`, default 300). Don't let two servers use one database without [clustering](clustering.md).

### Repeating a start safely

If a start request times out, you can't know whether the workflow runs. Send an `Idempotency-Key` header (up to 200 characters, for
example your order number) with every start, and send the same request with the same key again:

```bash
curl -X POST http://localhost:5000/api/v1/workflows/{id}/execute \
  -H "Idempotency-Key: order-4711" -H "Content-Type: application/json" \
  -d '{ "inputs": { "order": 4711 }, "correlationId": "order-4711" }'
```

| The key's run | Answer |
| --- | --- |
| There is none | The run starts |
| It exists, for the same request | Its id, with the header `Idempotency-Replayed: true`. `execute/sync` waits for it or returns its result |
| It exists, for a different request | `422`, nothing starts |

- Keys belong to the caller: two callers can use the same key.
- A key stays with its run. **A failed run isn't started again by its key**; use a new key for a new attempt.
- Run history in NATS can't keep keys; a request with one gets `400`. Use SQLite, Postgres or SQL Server.

### Being told when a run ends

Instead of asking for a run's state again and again, let DotFlow tell you. An administrator configures who can be told:

```json
"Completion": {
  "Endpoints": {
    "orders": { "Url": "https://orders.internal/dotflow/completed", "Secret": "at least 16 characters" }
  }
}
```

The secret can come from an environment variable: `Completion__Endpoints__orders__Secret`. A start names the endpoint with
`"callback": "orders"`. It can't give an address, and an unknown name gets `400`.

When the run ends, in whatever way, the endpoint gets a `POST`:

```json
{
  "noticeId": "…", "executionId": "…", "workflowId": "…", "workflowRevision": 3,
  "state": "Completed", "correlationId": "order-4711",
  "startedAt": "…", "completedAt": "…", "error": null, "outputsSaved": true
}
```

It has no outputs: get them with `GET /executions/{id}/detail`.

| Header | Content |
| --- | --- |
| `X-DotFlow-Notice-Id` | The notice's id |
| `X-DotFlow-Timestamp` | When this attempt was made, in Unix seconds |
| `X-DotFlow-Signature` | `v1=` and the hexadecimal HMAC-SHA256, with the secret as key, of timestamp + `.` + body |

**What the receiver must do**

- **Check the signature** over the body as received, and refuse old timestamps.
- **Answer with 2xx within 10 seconds.** Anything else, redirects included, is a failure. DotFlow tries again after 5 seconds, then
  after twice as long each time, up to an hour, for 7 days.
- **Expect a notice more than once**, and tell by `noticeId`.
- **Not rely on it alone**: ask for runs that stay quiet for too long.

| Admin endpoint | Description |
| --- | --- |
| `GET /completion-notices?state=&endpoint=` | Notices, newest first. `state` is `Waiting`, `Delivered` or `GivenUp` |
| `POST /completion-notices/{id}/retry` | Send one that wasn't delivered now, and try it for another 7 days |

`GET /status` shows how many are `waiting` and `givenUp`. It needs SQLite, Postgres or SQL Server for the run history; with NATS, a start with a
`callback` gets `400`.

### Answering a waiting run

`POST /api/v1/signals/{token}` answers a wait. The whole address comes from the workflow, which makes it with `builtin.signal-address`
and sends it to whoever will answer. It needs no API key: the address is the permission, so treat it as a secret.

The body is JSON, up to 1 MB, and becomes the wait's `received` output.

| Response | Meaning |
| --- | --- |
| `202` | Taken |
| `200` | There already was an answer, and it stays. So sending an answer again does no harm |
| `400`, `413` | Not usable, or too long. A better one can still be sent |
| `403` | The wait's type doesn't take answers at an address |
| `404` | Not an address of this server |
| `410` | Too late: the deadline has passed or the run is over |

An administrator sets `Signals:PublicUrl` to the address at which others reach the server. `GET /executions/{id}/detail` lists what a run
waits for under `waits`. More in [how waits are answered](architecture/changes/w6-signal-address.md).

## Waits (`/api/v1/waits`)

| Method & path | Who | Description |
| --- | --- | --- |
| `GET /waits?workflowId=&type=&correlationId=&reference=` | signed in | Open waits of all runs (paginated), the longest waiting first |
| `POST /waits/{executionId}/{nodeId}/answer` | whoever the wait's type allows | Answer one |
| `POST /waits/answer` | whoever the wait's type allows | Answer an approval by its `type` and `reference` |
| `GET /wait-types` | `WorkflowRead` | The types, and how many open waits use each |
| `PUT /wait-types/{id}?confirm=` | `Admin` | Add or change a type |
| `DELETE /wait-types/{id}?confirm=` | `Admin` | Delete a type |

**Listing:** whoever can read runs sees all waits; others see only those they may answer. Each has `executionId`, `workflowId`, `nodeId`, `type`,
`since`, `deadline`, `correlationId`, and `mayAnswer` with a `reason` if not.
An [approval](architecture/changes/t2-approval-step.md) has `isApproval: true`, its `question` and `values`, and takes only an answer with `"approved": true` or `false`. If it has an own `reference`, that is there too, and the list can be filtered by it.

**Answering:** the answer goes into a field, so that there is room for the person it is given for:

```json
{ "answer": { "approved": true }, "onBehalfOf": "ben" }
```

- **`onBehalfOf`** is optional and needs the role `Delegate`. The type's rule is checked for the caller, not for that person.
- **Other fields, or no `answer`, get `400`.** For an answer without content send `{ "answer": null }`.
- **The responses are those of [the address](#answering-a-waiting-run).** `403`: this caller may not, and the wait stays open. `404`: the run doesn't
  wait there (yet).

**Who may answer:** without a type, or if the type names nobody, the roles `Responder` and `Admin`. If it names roles or callers, only those, and an
administrator who isn't named can't.

```json
{ "displayName": "Refunds", "roles": ["RefundApprover"], "callers": [], "ways": ["api"] }
```

- **`replaces`:** a newer approval replaces an older one with the same own reference (default: it fails). [More](architecture/changes/t2-approval-step.md#two-runs-with-the-same-reference).
- **`ways`:** `api`, `address`. Without them: `api` if somebody is named, otherwise both.
- **A change that affects open waits gets `409`** with `needsConfirmation` and `openWaits`. Repeat it with `?confirm=true`.
- **A type from the server's settings** (`Waits:Types`) has `locked: true` and can only be changed there (`409`).

- **`answers`:** how messages of a [source](#message-sources-apiv1message-sources) answer its waits.

More in [who may answer a wait](architecture/changes/t1-wait-types.md).

## Message sources (`/api/v1/message-sources`)

`POST /messages/{source}` takes the signed messages of other systems. They start workflows or answer waits:
[how it works, and what the sender hears](architecture/changes/t3-message-sources.md). Messages can also [come from NATS](architecture/changes/t4-nats.md).

| Endpoint | Role | Purpose |
| --- | --- | --- |
| `GET /message-sources` | `WorkflowRead` | The sources, who uses them, and how many messages were set aside |
| `PUT /message-sources/{id}?confirm=` | `Admin` | Add or change one. Without `secret` the one from before stays |
| `DELETE /message-sources/{id}?confirm=` | `Admin` | Delete one, with its messages |
| `POST /message-sources/{id}/try` | `WorkflowWrite` | What `{ "body": …, "headers": … }` would do. Nothing happens |
| `GET /message-sources/{id}/messages?setAside=` | `WorkflowWrite` | The last messages and what became of them |
| `GET /message-sources/{id}/messages/{messageId}` | `WorkflowWrite` | One of them whole. The list leaves out a body of more than 1 MB |
| `POST /message-sources/{id}/messages/{messageId}/retry` | `WorkflowExecute` | Send one through again that was set aside |
| `DELETE /message-sources/{id}/messages/{messageId}` | `WorkflowWrite` | Forget one |

```json
{ "signature": "hmac-sha256", "secret": "…", "idFrom": null, "enabled": true, "workflows": null }
{ "kind": "nats", "connection": "events", "stream": "ORDERS", "subject": "orders.>", "consumer": null, "startWith": "all" }
```

- **`kind`** is `webhook` unless it says otherwise. The other settings depend on it, and `GET /message-kinds` (`WorkflowRead`) lists them.
- **`address`** is only there for a webhook, and **`receiver`** (`state`, `since`, `problem`, `lastMessageAt`) only for a source that DotFlow listens to. It is the state on the server that answers.

## Message connections (`/api/v1/message-connections`)

How to reach a message broker. [More](architecture/changes/t4-nats.md#connections).

| Endpoint | Role | Purpose |
| --- | --- | --- |
| `GET /message-connections?use=` | `WorkflowRead` | The connections: name and kind, and for an `Admin` also the settings without secrets. With `use=true` also `usedBySources` and `usedByWorkflows` |
| `PUT /message-connections/{id}?confirm=` | `Admin` | Add or change one. Secrets that are left out stay, unless the address changes |
| `DELETE /message-connections/{id}?confirm=` | `Admin` | Delete one |
| `POST /message-connections/{id}/test` | `Admin` | Connect, and say what was found: `{ "works": true, "detail": "…" }` |

```json
{ "kind": "nats", "url": "nats://nats.example.com:4222", "signIn": "user", "user": "dotflow", "password": "…", "workflows": null }
```

`workflows` lists the workflows whose approvals may ask through it; `null` or empty: all.

One that is used gets `409` with `needsConfirmation` and `usedBy`. Repeat the request with `?confirm=true`.

A change that somebody would notice gets `409` with `needsConfirmation` and `usedBy`.

## Modules 📦 (`/api/v1/modules`)

Read endpoints are available to any authenticated reader; management verbs (Phase 2.8) require
elevated policies.

| Method & path                | Description                                            | Policy |
| ---------------------------- | ----------------------------------------------------- | ------ |
| `GET /modules`               | List summaries; `?category=`, `?q=`, `?groupByCategory=true` | Read |
| `GET /modules/{moduleId}`    | Full details incl. schema, `enabled`, `availableVersions`; `?version=` | Read |
| `POST /modules/upload`       | Install a `.wfmod` package (multipart, field `package`) → `201` + details/warnings; `422` invalid, `409` duplicate | Admin |
| `POST /modules/{moduleId}/enable` / `.../disable` | Toggle a module (optional `?version=`) | WorkflowWrite |
| `DELETE /modules/{moduleId}?version=` | Uninstall a packaged module; `409` if depended-upon / in use / not packaged | Admin |

```bash
curl -X POST http://localhost:5000/api/v1/modules/upload \
  -H 'X-API-Key: my-admin-key' \
  -F 'package=@my-module.wfmod'
```

See the [Module Author Guide](module-author-guide.md#-the-wfmod-package-format-phase-28) for the
`.wfmod` format, the `minEngineVersion` gate, `contentHashes` integrity, versioning/pinning,
hot-reload, and signing.

### Module signing / trusted publishers

Package signing is optional. By default unsigned or untrusted packages **install with a warning**.
To enforce it, configure:

```jsonc
"Modules": { "Security": {
  "RequireSigned": true,
  "TrustedPublishers": { "Certificates": [ { "Name": "Acme", "Thumbprint": "…SHA-256…" } ] },
  "TrustedPublicKeyTokens": [ ]   // older strong-name check: accepted, but only "key pin only"
} }
```

With `RequireSigned=true`, an unsigned or untrusted package upload is refused with `422`. Upload
responses and `GET /api/v1/modules` include a `trust` object. Trusted publishers can also be managed
under `/api/v1/settings/module-publishers`. See [module signing](module-signing.md).

## Variables 🔧 (`/api/v1/variables`)

Scoped by `?scope=global|workflow|execution` (+ `?scopeId=` for workflow/execution).

| Method & path                          | Description                              |
| -------------------------------------- | ---------------------------------------- |
| `GET /variables`                       | All variables in the scope               |
| `GET /variables/{name}?version=`       | One variable (specific version optional) |
| `PUT /variables/{name}`               | Set value (creates a new version)        |
| `DELETE /variables/{name}`            | Hard-delete the variable + history       |
| `GET /variables/{name}/history`       | All versions                             |

A `null` value is stored as a *present null* entry, distinct from a missing variable (`404`).

See [Workflow Variables](variables.md) for how these scopes layer at run time.

**Writing a `global` variable requires the `Admin` role** — a global is shared by every workflow, so
changing one is an environment action rather than ordinary authoring. Reads stay on `WorkflowRead`
(the designer's binding picker depends on them), and `workflow`/`execution` scope writes stay on
`WorkflowWrite`. Global values are managed from **Settings → Global variables** in the designer.

> 🔒 **For credentials, mark the variable as secret.** Its value is then stored encrypted and never returned. Every other global value is stored
> and returned in plaintext. See [Secrets](secrets.md).

## Scripts 📜 (`/api/v1/scripts`)

Sandboxed multi-language script execution and library management (see [Scripting](scripting.md)).

| Method & path                          | Policy         | Description                                        |
| -------------------------------------- | -------------- | -------------------------------------------------- |
| `POST /scripts/test`                   | WorkflowWrite  | Run a script; returns result, logs, staged variable updates, duration |
| `GET /scripts/languages`               | WorkflowRead   | Registered executor ids + display names            |
| `GET /scripts/libraries?language=`     | WorkflowRead   | List libraries (optional language filter)          |
| `GET /scripts/libraries/{id}`          | WorkflowRead   | One library                                        |
| `PUT /scripts/libraries/{id}`          | WorkflowWrite  | Create/update a library                            |
| `DELETE /scripts/libraries/{id}`       | WorkflowWrite  | Delete a library                                   |

`POST /scripts/test` body:

```json
{
  "language": "javascript",
  "code": "return input.a + input.b;",
  "inputs": { "a": 2, "b": 3 },
  "libraries": [],
  "config": { "timeoutSeconds": 5, "allowNetwork": false, "allowFileSystem": false, "allowedPaths": [] }
}
```

Response (a script *error* is reported in a `200` body with `success: false`):

```json
{ "success": true, "result": 5, "logs": [], "variableUpdates": {}, "durationMs": 12.4, "error": null }
```

Config is clamped to the host `Scripting:*` ceilings. Unknown language or empty code → `422`.

## Real-time 📡 (`/hubs/workflow`)

A SignalR hub streams execution/node lifecycle events to subscribed clients in real time
(no polling). Requires the `WorkflowRead` policy; browser clients pass the JWT via the
`access_token` query string. Subscribe with `SubscribeToExecution(executionId)` /
`SubscribeToWorkflow(workflowId)` (or `SubscribeToAll()` for admins). See
[**Real-Time Hub**](realtime.md) for the full event catalog, auth, reconnection, and CORS.

## Monitoring 📊 (`/api/v1/health`, `/status`, `/metrics`)

| Method & path            | Description                                            |
| ------------------------ | ----------------------------------------------------- |
| `GET /health`            | Component health report (`200` healthy / `503` unhealthy) |
| `GET /health/ready`      | Readiness (persistence)                               |
| `GET /health/live`       | Liveness (actor system)                               |
| `GET /status`            | Provider + health, module count, active executions, uptime, version, completion notices that wait or were given up. With `Require=true`, only callers with `WorkflowRead` also get `spill`, `outboundHttp`, `dataProtection`, `messageSources` and `cluster` |
| `GET /metrics`           | Execution counters (Prometheus exporter → Phase 2.7.P2) |

---

## Webhooks 🪝 (`/api/webhooks`) — feature tooling

Webhook **management** intentionally lives at `/api/webhooks` (not `/api/v1/...`): it is feature
tooling for external triggers rather than a versioned resource. The trigger route is
`ANY /webhooks/{webhookId}`; management is `POST/GET/GET{id}/PUT/DELETE /api/webhooks`, with
`WorkflowRead` for reading and `WorkflowWrite` for changes. The trigger route needs no sign-in. Signature
validation happens inside the webhook trigger dispatcher. A `/api/v1/webhooks` alias may be added
later (2.7.P5) if a consumer needs it.

---

## Rate limiting 🚦

Off by default. Enable a fixed-window limiter (keyed by API key / caller id) via config:

```jsonc
"Api": { "RateLimit": { "Enabled": true, "PermitLimit": 100, "WindowSeconds": 60 } }
```

Over-limit requests receive `429 Too Many Requests` with a `Retry-After` header.

---

## OpenAPI 📖

The generated OpenAPI document is served at `/swagger/v1/swagger.json` (Swagger UI at `/swagger`
in Development). Both the `ApiKey` and `Bearer` security schemes are registered so the
**Authorize** button works.
