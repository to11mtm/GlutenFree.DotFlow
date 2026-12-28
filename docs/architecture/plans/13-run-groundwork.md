# Plan 13: groundwork, runs that can be explained and linked

**Status:** design, 2026-12-19; Q1, Q2, Q3 and Q5 accepted by the owner the same day. G0 to G6 are done. This is step 1 of [plan 11](11-business-process-options.md#order) (P1 to P6).
Written against `feature/phase-4.4-shared-stores` @ `6cd720d`, by reading the code, not by running it.

## Result

After this plan, for every run started through the API or a webhook on SQLite or Postgres:

1. the exact definition it ran can be shown, and who saved it;
2. its result can be read later;
3. repeating a start request never starts a second run;
4. it always reaches a recorded end, also when its process is killed;
5. a configured system is told about that end, at least once;
6. it can be found by the caller's own reference.

It is useful without the process solution, and it doesn't include the wait node or tasks.

## Order

| Step | What | Depends on |
| :-: | --- | --- |
| G0 | Merge the clustering line | |
| G1 | Definition revisions (P1) | G0 |
| G2 | Audit log (P6) | G1 |
| G3 | Run record first: accept, begin, end (base for P2 to P4) | G0 |
| G4 | Final outputs (P2) | G3 |
| G5 | Idempotent start, correlation id, on behalf of (P3, P5) | G3 |
| G6 | Completion notices (P4) | G3, G5 |

One commit or more per step, each usable alone. G1 and G3 can go in parallel, but both add migrations and change
`WorkflowSupervisor`.

## G0: merge

**Done 2026-12-19:** `feature/FSL` fast-forwarded from `98b1e69` to `6cd720d` (the same commits as PR 5).

| Check | Result |
| --- | --- |
| `Workflow.Tests` (without `Category=Finding`) | 2577 passed, 0 failed, 1 skipped |
| `Workflow.Tests.UI` | 843 passed, 0 failed |
| `Workflow.Tests.Integration` (Docker) | 165 passed, **1 failed**, 2 skipped |
| API and UI started, one workflow run | Completed; `blazor.web.js` is served; `outputs` was null (see G4) |

The failure, `AzuriteBlobModuleTests.Azurite_InvalidConnectionString_FriendlyFail`, also fails on `98b1e69`: a DNS error leaves
`AzureBlobModule` as an exception instead of a failed result. (Fixed on 2026-12-27; `CloudModuleUnitTests` tests it without a network.)

- `feature/phase-4.4-shared-stores` contains `feature/phase-4.4-clustering`, `feature/akka-1.6` and the three `claude/*` worktree
  branches, and is 49 commits ahead of `feature/FSL` and 0 behind: a fast-forward.
- **It moves the product to Akka.NET `1.6.0-beta10`**, also when clustering is off, and with it
  to **.NET 10**, which that version requires. Accepted (Q1); a release needs the final 1.6.
- Gate: `Workflow.Tests`, `Workflow.Tests.UI` and, with Docker, `Workflow.Tests.Integration` pass on the merged branch.

Migrations then continue at Postgres 009 and SQLite 010. Clustering hasn't been released, so no mixed-version cluster has to be
supported.

## G1: definition revisions

**Built 2026-12-19** (Postgres migration 009, SQLite 010). Where it differs from the design below, or adds to it:

- **The requested revision is a field of `CreateWorkflowInstance`**, not of `ExecutionStartOptions`: those are stored in
  every checkpoint, so a new field there changes the checkpoint format. A missing revision is a 404.
- **`UpdateAsync` returns what it saved.** Reading the workflow again could return someone else's later save, and the
  client would then overwrite that one without a conflict.
- **`saved_by` is a parameter of create and update.** G2 replaces it with the `ChangeContext`.
- **The execution page names the revision** and links to the designer's history view, which shows the definition that
  ran. That view used to paint old runs on the current definition. A run of a *deleted* workflow can't be opened there;
  the API still returns its revisions.
- **Restoring** an old revision has no button yet. Through the API, the saved copy needs the current revision number.
- A run that recovery had to create a record for (its node died before writing one) has no revision. G3 removes that case.

**Today:** `UpdateAsync` overwrites the only copy. `WorkflowDefinition.Version` is text that stays `1.0.0` unless someone edits
the JSON: the designer never changes it. The API refuses only an *older* version, so two people who save the same version
overwrite each other without notice.

**Design:** every save stores an unchangeable **revision**, a number the server assigns (1, 2, 3...). `Version` stays as a label
for people and loses no behaviour.

```text
workflow_revisions
  workflow_id, revision      primary key
  definition                 JSON, as saved
  version_label, saved_at
  saved_by                   null for revisions made by the migration
workflows   + revision       the current one
executions  + workflow_revision   null = unknown (runs from before)
```

- **Saving** increments `workflows.revision` with a conditional update and inserts the revision row, in one transaction.
  `IWorkflowRepository` gets `GetRevisionAsync` and `ListRevisionsAsync`.
- **Conflicts:** `WorkflowDefinition` gets an optional `Revision`. A GET fills it and a PUT sends it back; if it isn't the current
  one, the answer is 409. Without it, saving works as today, so old clients keep working. Export leaves it out.
- **Running:** the run records the revision of the definition the supervisor resolved, which can be newer than the one the API read.
  `POST /workflows/{id}/execute?revision=7` runs that revision. If it can't be loaded the start **fails**. Today's fallback to
  the definition in the message is only acceptable when no revision was asked for.
- **API:** `GET /workflows/{id}/revisions` and `/revisions/{n}`. Restoring an old one is an ordinary save of its content.
- **Designer:** shows the revision, sends it on save, and on a 409 offers to reload or save as a new workflow. The execution page
  shows the definition that ran.
- **Migration:** each existing workflow becomes revision 1.
- **Purge** deletes the revisions with the workflow. A normal delete keeps them.
- **NATS** has no transaction over several keys: no revisions there. `execute?revision=` is refused with a clear message.
  *(Superseded: see [Revisions in NATS](#revisions-in-nats).)*

**What a revision doesn't pin:** module versions (unless the node pins one), script libraries, stored variables and database
connections. The execution page should say so, so that nobody reads more into it.

Secrets are no problem here: a secret variable can't have an initial value in a definition (plan 08). Anything typed directly into a
property or script has always been stored, but now old copies remain after it is removed; `docs/secrets.md` must say so.

### Revisions in NATS

**Built 2026-12-25.** `NatsWorkflowRepository` passes the same `WorkflowRevisionContract` as the SQL stores. This replaces Q5 for
revisions only.

```text
WF_WORKFLOWS bucket
  {workflowId}                      the workflow, with its current revision in full
  {workflowId}.rev.{lineage}.{n}    each earlier revision
```

- **A save is two writes:** copy the current revision *n* to its own key, then replace the workflow with *n+1* if nobody else has
  (compare-and-set). The second write is the save. A crash between them leaves a copy of *n*, which is still current: reads don't
  use it, and the next save finds it there. Writing *n+1* to its key first would leave a revision that was never saved.
- **Purge** removes the workflow first, then the revisions. If it is interrupted, nothing can be read any more, and purging again
  removes the rest.
- **`lineage`** is made at create. A workflow created again under a purged id can't meet revisions of the old one.
- **One key per revision, not KV history:** that keeps at most 64 entries, and a delete or restore would use one up.
- **Delete and restore are conditional too.** They used to write back what they had read, which could undo a save. Creating a
  workflow whose id exists now fails, as in SQL; it used to replace it.
- **No newer server needed.** Atomic batch publish would make it one write, but needs NATS server 2.12 and `allow_atomic` on the
  stream. NATS.Net 2.7.3 can set that flag but has no publisher for it; that is in the package `Synadia.Orbit.JetStream.Publisher`,
  a preview at the time of writing. The tests run on 2.10.

**An audit log in NATS** (G2) is possible for workflow changes, but not built. Two ways:

| | How | Cost |
| --- | --- | --- |
| Atomic batch | The change and an audit key in the same bucket are one write | Server 2.12, a preview package or own batch headers |
| Same trick as here | The workflow document carries the audit entry of its last change, and the next change first copies it to an audit key | Works on 2.10. Reading must include entries not copied yet. Purge has to write its entry before it removes the workflow, so a crash can leave an entry for a purge that has to be repeated |

Cancelling a run changes no workflow document and is in no transaction with one, so its entry is a separate write either way.

## G2: audit log

**Built 2026-12-25** (Postgres migration 010, SQLite 011). In addition to the design below:

- **Only stores that can write both in one transaction have the log** (`IPersistenceProvider.Audit`). NATS has none, and
  a composite provider uses its workflow store's log for cancels too, so there is always one log or none.
- **A cancel writes its row before the run is told.** The row means "asked to cancel". A cancel of a run that has already
  ended writes nothing.
- **`correlation_id`** comes from the `X-Correlation-Id` header, cut to 200 characters.
- **When the server stops**, its runs now say "Cancelled" rather than "Cancelled by user".
- There is no page for it in the UI yet.

```text
audit_log (insert only)
  id, at, actor, actor_verified, action, target_type, target_id,
  workflow_revision, correlation_id, details
```

- **Covers** creating, saving, deleting, restoring and purging a workflow, and cancelling a run. Starts are on the run record.
  Settings keep their own lists for now (Q4).
- **Written in the same transaction** as the change: the repository methods take a `ChangeContext` (actor, verified, correlation
  id). If the audit row can't be written, the change doesn't happen.
- `actor` comes from `ResolveCallerId`. `actor_verified` is false when authentication is off, because callers can then name
  themselves.
- `CancelExecution` carries the caller. Today history only says "Cancelled by user".
- `details` holds names and ids, never definitions or values. Rows survive a purge.
- `GET /api/v1/audit`, Admin only, with filters and paging. Nothing in the API changes or deletes rows.

This is a log beside the state, good for "who changed this". It isn't tamper-proof; plan 12 covers that for human decisions.

## G3: the run record comes first

**Built 2026-12-25** (Postgres migration 011, SQLite 012: `begin_token`). Where it differs from the design below, or adds to it:

- **Begin carries a token of the executor.** If the database wrote a Begin but its answer was lost, the executor asks again and
  recognises its own Begin. Without the token it would take itself for another executor and leave the run.
- **`UpdateExecutionStatusAsync` is gone.** `EndExecutionAsync` says whether it ended the run, the run had already ended, or there
  is no record. It can also require the state it ends, so a start that is refused or never happened can't end a run that has begun.
- **A run without an accepted record** (started past the API) is inserted by Begin.
- **If the engine answers too late but the run has begun,** the caller gets its id: it is a started run.
- **A `Pending` run can be cancelled**, also when no executor has it yet.
- **The start limit is 15 seconds.** While a node drains, the API asks again every half second.
- **During a rolling update more starts can be refused** than before. A new run whose id belongs to a shard of the stopping node
  waits, and gets 503 if the node needs more than 15 seconds to finish its runs. It used to move to another node under a new id.
  Moving empty shards off a draining node early would avoid that; it isn't built. A caller that repeats the request with
  its idempotency key (G5) continues the refused run; without a key it starts a new one, and the refused one is failed as "never
  started".
- **Settings:** `RunCleanup:PendingLimitSeconds` (300) and `RunCleanup:HostLeaseSeconds` (60).
- Runs without a store behave as before: there is nothing to record, and nothing to clean up.

**Today:** the executor creates the history record after it has started, and continues without one if that fails. Nodes already
wait for this step (`HandleExecutionRecordCreated` starts them), which makes it the right place for a guard. At the end, the
status is written once; if that fails it is only logged. Without clustering, a killed process leaves its runs *Running* forever.

**Design:** three steps, each a conditional write in `IExecutionHistoryRepository`:

| Step | Who | Write | If it doesn't match |
| --- | --- | --- | --- |
| **Accept** | API, before asking the supervisor | insert as `Pending`, without inputs | G5: the key was used before |
| **Begin** | Executor, where it creates the record today | `Pending` → `Running`, with redacted inputs and revision | Another executor has it: stop, write nothing, start no node |
| **End** | Executor, entity or recovery | not terminal → terminal | Already ended: the first result stays |

```mermaid
sequenceDiagram
    participant C as Caller
    participant A as API
    participant D as Database
    participant X as Executor
    C->>A: execute (Idempotency-Key)
    A->>D: Accept: insert Pending
    A->>X: start this execution id
    A-->>C: 202 + execution id
    X->>D: Begin: Pending → Running
    Note over X: only now the first node starts
    X->>D: End + outputs + notice (one transaction)
    D-->>C: notice, delivered by a worker
```

- **The id is made by the API** and passed in `CreateWorkflowInstance`. `ActorWorkflowLauncher` (webhooks) and
  `ActorWorkflowExecutionService` share one start path; today the code exists twice.
- **Inputs aren't stored at Accept**: the secrets to hide are known only after the executor has loaded the stored variables.
- **A start that is refused** (validation, full drain) ends the record as `Failed` with the reason. This includes port errors, which
  the executor finds before Begin.
- **A failed database call is not "no match".** Begin and End are retried with growing backoff (1 s to 30 s). A run whose Begin
  can't be written doesn't start, and after a minute gives up. This is a change: today such a run continues without history. With one
  database it makes no difference, because the API couldn't have loaded the workflow either.
- **An End that can't be written** keeps the executor alive and retrying. In a cluster, the entity already does this.
- **Draining:** an entity on a stopping node now forwards a new run under a *new* id. The id is on record, so that has to change:
  the node answers "try again", and the API repeats with the same id until its time limit, then returns 503. The record stays
  `Pending` and a retry with the same key continues it.
- **A resumed run** is already `Running`: it skips Begin. Ownership protects it, as now.

### Runs left behind

| Situation | Who cleans up | Result |
| --- | --- | --- |
| `Pending` for more than 5 minutes | Recovery coordinator (cluster) or startup service (single) | `Failed`: "never started" |
| `Running`, node gone, cluster | Recovery, as today | `Failed` or resumed |
| `Running`, from before this process started, single node | New startup service | `Failed`: "the process stopped before the result was saved; some steps may have run" |

The startup service acts only while it holds the distributed lock `single-node-host`, renewed while the process runs. Two processes
on one database without clustering isn't supported; the lock keeps the second from failing the first one's runs, and it logs a
warning. After a crash the service waits for the old lease to expire. A `Pending` run that a slow executor still tries to begin
loses cleanly, because Begin is conditional.

On NATS, Begin and End use the key's revision for the same effect.

## G4: final outputs

**Built 2026-12-26** (no migration: the column existed). Where it differs from the design below, or adds to it:

- **`outputsSaved` isn't stored.** A completed run with saved outputs has a map, which is empty if the run had none; without
  saved outputs it has null.
- **Outputs are masked per node, as JSON.** `{nodeId}.{port}` never equals a secret's name, and the redactor can't look into
  typed objects.
- **A store can refuse a value that serialises fine**: Postgres a null character in a text, NATS more than its message limit.
  Retrying that would never end. From the third attempt on, a failed End is repeated at once without the outputs. During an
  outage both fail, so the outputs aren't lost by it.
- **Begin does the same with the inputs.** Since G3 such an input kept the run from starting; now it runs, and its record has no inputs.
- **`GET /executions/{id}`** also reads the record of a run that has just ended, and waits up to 1 s for it.

**Today:** `ExecutionRecord.Outputs` exists in the model, tables and API, but the engine never writes it. A live status has no
outputs either. Because `execute/sync` usually reads the live status of a just-finished run, it returns `outputs: null`.

**Design:**

- **End** takes the outputs, redacted with `Secrets.Map`, as `{nodeId}.{port}` (the format of `GatherWorkflowOutputs`).
- **The status never depends on the outputs.** They are serialised first. If that fails, the run still ends as `Completed`, with
  `outputsSaved: false` and a warning in the log. The same applies when a cluster entity writes the end for a lost executor.
- `outputsSaved` is in the status and detail responses, so "no result" and "result lost" look different. Runs from before this
  change have it false.
- Failed and cancelled runs have no outputs. Their node records remain.
- **`execute/sync`** waits for the *recorded* end. If the live run is over but the record isn't there within 5 s, it returns the
  live state with `outputsSaved: false`.
- Secret values are masked in results too. A workflow that has to hand over a secret can't do it through its outputs.

Callers depend on node ids as output names. A declared output contract would be better, and belongs to the automation catalogue in
plan 12.

## G5: idempotent start and correlation

**Built 2026-12-26** (Postgres migration 012, SQLite 013). Where it differs from the design below, or adds to it:

- **The key is looked up before the workflow.** A repeated request gets its run also when the workflow was changed or deleted since.
- **A `Pending` run is started as the revision it was accepted with**, not as the current one.
- **The hash covers what the caller wrote**: workflow id or name, revision, inputs, write mode, correlation id and `onBehalfOf`.
  The order of JSON properties doesn't matter. The same workflow by id and by name are two different requests.
- **Asking the engine twice for one run is safe.** The supervisor and the cluster entity answer with the run they have. They used to
  refuse, which would have ended the run as `Failed`.
- **`Delegate` is needed in addition** to the right to start runs. Admins need it too: it says that the system signs people in itself.
- **Empty values and control characters are refused** (400), since Postgres can't store a null character.

```text
executions
  + request_caller, request_key    unique together when a key is given
  + request_salt, request_hash
  + correlation_id                 indexed
  + on_behalf_of
  + callback_endpoint              used by G6
```

`POST /execute`, `/execute/sync` and `/execute/{name}` accept:

| Input | Where | Meaning |
| --- | --- | --- |
| `Idempotency-Key` | header, up to 200 characters | Same caller and key: the same run |
| `correlationId` | body, up to 200 characters | The caller's reference. Never interpreted |
| `onBehalfOf` | body | The person the calling system acts for |

**The same key again:**

| Existing run | Answer |
| --- | --- |
| Other workflow, revision, inputs or options (compared by hash) | 422, nothing starts |
| `Pending` | Its id, after asking the supervisor again with that id. Begin makes sure only one executor wins |
| Running or ended | Its id. `sync` waits for it or returns its result |

A repeated answer has the header `Idempotency-Replayed: true`. A key is valid as long as its run record exists: a run that ended
`Failed` isn't restarted by the same key. The hash is salted per run, because inputs can contain secrets that are easy to guess.

- **`onBehalfOf` gives no rights.** It is stored beside `TriggeredBy`, never instead of it. With authentication on, only a caller with
  the new role `Delegate` may send it; others get 403.
- `GET /executions?correlationId=` works without `workflowId`, which is required today.
- Webhook runs get `TriggeredBy = webhook:{id}`. Today they say `system`.
- With NATS, a request that has a key is refused (400). Ignoring the key would be a broken promise.

Workflows can't read these values yet. Add that when something needs it.

## G6: completion notices

**Built 2026-12-26** (Postgres migration 013, SQLite 014). Where it differs from the design below, or adds to it:

- **The message is fixed when the run ends** and kept in the notice, so every attempt sends the same text, and a notice that still has
  to be sent survives purging its workflow. Delivered and given-up notices are purged with it.
- **If the notice can't be written, the end isn't either**, and the end is tried again as usual.
- **The end waits up to 2 s for the run's node records** that are still being written, so that whoever is told of the end finds them.
  Records of nodes inside loop, branch and parallel bodies are written by another actor and can still come a moment later.
- **Each endpoint is served on its own**, so one that doesn't answer keeps no other waiting. Notices to an endpoint that was removed
  from the configuration wait until it is there again; they show in `/status`.
- **A start that is refused** after the run was accepted (for example by validation) also ends a run, and sends a notice.
- **The callback is part of the request** that an idempotency key stands for.
- **A secret needs 16 characters or more**, and a wrong setting keeps the server from starting.
- Format, headers and signature are in the [REST API](../../rest-api.md#being-told-when-a-run-ends).

**Configuration** (Admin, server settings; the secret can come from an environment variable):

```json
"Completion": {
  "Endpoints": {
    "process-solution": { "Url": "https://process.internal/dotflow/completed", "Secret": "..." }
  }
}
```

A start request names an endpoint: `"callback": "process-solution"`. An unknown name is refused (400). **Callers can never give a
URL**, so this opens no way to make the server call arbitrary addresses.

**Writing.** When End turns a run with a `callback_endpoint` terminal, the repository inserts a `completion_notices` row in the same
transaction. It is in the repository because the executor, the entity, recovery and the startup service all end runs. One notice
per run (unique execution id).

**Sending.** A hosted service on every node takes due rows with a conditional lease of 60 s:

- `POST` with notice id, execution id, workflow id, revision, state, correlation id, start and end time, error, `outputsSaved`.
  **No outputs**: the receiver fetches them with its own permissions.
- Signed with HMAC-SHA256 over timestamp and body. Timeout 10 s, redirects not followed.
- Any 2xx is delivered. Otherwise it retries after 5 s, doubling up to one hour, for 7 days; then it is marked `given up` and logged
  as an error.
- `GET /completion-notices?state=` and `POST /completion-notices/{id}/retry` for Admins. The number waiting and given up is in
  `/status`.

**Promise: at least once.** A receiver can get a notice twice and must use the notice id. It should also check runs that stay
quiet for too long. SignalR events stay as they are, for live screens.

Needs SQLite or Postgres for history. Otherwise a request with a callback is refused (400).

## Tests that prove it

Each is red without its production change (worklog §2). Store behaviour is tested by contract tests that run against SQLite and
Postgres, not against in-memory fakes.

| Step | Test |
| --- | --- |
| G1 | Two parallel saves from the same revision: one succeeds, one gets 409, and no revision is lost |
| G1 | Save, run, save again: the run still shows the first definition. `?revision=` of a missing revision starts nothing |
| G2 | A failing audit insert leaves the workflow unchanged |
| G3 | Two executors with one execution id: one runs nodes, the other starts none |
| G3 | The database fails during End, then returns: the run is recorded as `Completed`, not `Failed` |
| G3 | **A real process is killed** after Accept, during a node and before End; after restart every run has an end |
| G3 | A run placed on a draining node keeps its id |
| G4 | `execute/sync` returns outputs. An output that can't be serialised still gives `Completed`, with `outputsSaved: false` |
| G4 | A secret in an output is masked in the stored record |
| G5 | 20 parallel starts with one key: one run, 20 equal ids. A changed input gives 422 |
| G5 | Killed between Accept and start, then retried with the same key: the run happens once |
| G6 | The receiver is down, then up: delivered. Killed between sending and marking: delivered again with the same notice id |
| G6 | A run failed by recovery or by the startup service also sends a notice |

## Compatibility

- All new columns are optional, and existing endpoints keep their behaviour without the new inputs.
- **Changed behaviour:** a run needs its record to start (G3); `GET /executions/{id}` can show `Pending` right after a start;
  runs interrupted by a crash become `Failed` at the next start instead of staying *Running*; `execute/sync` returns outputs and
  can take slightly longer.
- `IExecutionHistoryRepository` changes shape, and 19 test files use it, with 11 fakes of it between them. Replace the fakes with
  one shared, conditional in-memory implementation that passes the contract tests.

## Decisions

Q1, Q2, Q3 and Q5 were accepted as written on 2026-12-19. Q4 was presented as "leave them for now", without objection.

| # | Question | Decision |
| --- | --- | --- |
| Q1 | Merge with Akka.NET 1.6 **beta**? | Yes on `feature/FSL`. Before a release, move to the final 1.6 |
| Q2 | Should a run be refused when its history can't be written? | Yes. Without it, none of the promises above hold |
| Q3 | Is "publishing" (webhooks run the published revision, not the last saved one) part of this? | No. Callers can already ask for a revision. Add it when automations need an approval step before going live |
| Q4 | Move the settings' own audit lists into the audit log? | Later. They work, but keep only the last 200 or 50 entries |
| Q5 | Revisions, idempotency and notices on NATS? | No. Refuse them clearly and document SQLite or Postgres as the requirement. *Changed 2026-12-25 for revisions: [NATS keeps them](#revisions-in-nats). Idempotency and notices stay refused* |
