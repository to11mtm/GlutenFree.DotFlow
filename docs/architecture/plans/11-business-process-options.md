# Plan 11: business processes, options

**Status:** proposal, 2026-12-19. Direction from the owner the same day: probably cover **both** cases, automations with an
approval and long processes between people. **Steps 1 and 2 of the [order](#order) are built since** (2026-12-27, plans 13 and 14); the rest
was decided the same day, see [Decisions](#decisions). The descriptions of what DotFlow lacks are from before that. Code facts are from `feature/FSL` @ `98b1e69` and
`feature/phase-4.4-shared-stores` @ `6cd720d` (not merged yet), by reading the code, not by running it.

**Question:** should DotFlow itself become a workflow engine for business processes, usable by business analysts (BAs), QAs
and product owners (option A), or should that be a new solution that learns from DotFlow (option B, detailed in
[plan 12](12-process-engine-solution.md))?

## Recommendation

**Cover both cases with two engines and one place for human work.**

| Case | Runs in | Example |
| --- | --- | --- |
| An automation that sometimes needs a yes or no | DotFlow, with a new durable **wait** | "Import the file; if more than 1,000 rows change, ask first" |
| A process between people | The new process solution ([plan 12](12-process-engine-solution.md)), which starts DotFlow workflows for automated steps | "Purchase request with approvals, changes and escalation" |

Tasks, inbox, sign-in and the audit of human decisions exist **once**, in a **task service**. It is the first part of the process
solution to be built. Otherwise people would get two inboxes, and auditors two trails.

DotFlow itself gets no inbox, forms or groups, only the ability to wait for an answer. Of option A, that is A0, A1, A2 and a
limited A3. A4 to A6 move to the process solution; A7 stays an ordinary DotFlow feature.

**Which one to use:** it is a process, not an automation, if any of these is true: it can go back to an earlier step, several
people must act, a BA owns the design, or "where is my request?" is a question people will ask.

### The wait in DotFlow

- A `builtin.wait` node waits for a **signal** or a deadline, with the ports `received` and `timedOut`. It knows nothing about
  tasks: an approval is "create a task" followed by "wait". A ready-made approval node can combine the two.
- **Top level only at first.** The validator rejects a wait inside a loop, parallel block, try/catch, transaction, error-handler
  path or streaming region, because their progress isn't checkpointed. Anything needing more is probably a process.
- When only waits are left, the run is checkpointed and leaves memory. A signal or a due timer resumes it, on one node only.
- A signal that arrives before the node starts waiting is stored, and a repeated one is ignored. The address to signal contains
  a secret token.

It builds on the checkpoints of the clustering branch, with four changes:

1. They must work without a cluster.
2. A waiting run isn't an orphan: recovery must leave it alone, and a planned wait must not count as a failed resume.
3. **Checkpoints now have to survive upgrades.** Today one with another format version fails the run. That is fine after a crash,
   but not for a run that has been waiting for a week.
4. Some values can't be stored in a checkpoint (objects of script-defined classes, enums). A run holding one must fail clearly at
   the wait.

### Order

| Step | What | Gives |
| :-: | --- | --- |
| 1 ✅ | Merge the clustering branches; P1 to P6 [below](#dotflow-changes-worth-making-either-way). Design: [plan 13](13-run-groundwork.md) | Runs that can be explained and linked |
| 2 ✅ | The wait node (limited A3). Design: [plan 14](14-durable-wait.md); more ways to answer: [plan 15](15-answer-triggers.md) | Automations can wait for any system that can send a signal |
| 3 (next) | Task service (plan 12, milestone 1) | **Case 1 complete:** approvals with inbox and audit |
| 4 | Process core and the rest (plan 12, milestones 2 to 7) | **Case 2** |

Each step is useful if the next one never happens. The product comparison for step 3 is [done](12a-cases-and-products.md).

The rest of this page is the comparison behind this: what each option would mean **alone**.

## Why not one engine for both

DotFlow answers "run these steps on this data, now". A business process answers "where is this request, who has to act, and
why was it approved". The second kind waits for days, goes back to earlier steps, and belongs to people. DotFlow's run model
works against all three, so doing long processes in DotFlow means changing the core of an engine that is good at its current
job. The other way round, a process engine is too heavy for an automation with one question in it.

## What a business process needs, and what DotFlow has

| Need | DotFlow today | Gap |
| --- | --- | --- |
| Wait days for a person or an event | Nodes time out after 30 s by default; `builtin.delay` is capped at 5 min by default; a run lives in memory | Large |
| Survive a restart | Not on `feature/FSL`. The clustering branch saves checkpoints for workflows that opt in, with clustering on | Medium |
| Go back to an earlier step ("send back for changes") | `WorkflowValidator` rejects cycles. `while` repeats a body, but a body in progress can't be checkpointed | Large |
| Tasks, inboxes, deadlines, escalation | None | Large |
| Forms | None. Run inputs are JSON | Large |
| Know exactly which version ran | Saving overwrites the definition, and a run record has no version | Medium |
| A complete audit trail | Node history is detailed, but writes are best effort: if the store fails, the run continues | Medium |
| Who changed a definition | Not recorded. Audit lists exist for the outbound HTTP policy and trusted publishers (200 entries each) and secret variables (50) | Medium |
| Permissions per process | Global roles only (Admin, Developer, Viewer, ScriptApprover). Authentication is off by default, and then callers can name themselves with `X-Caller-Id` | Medium |
| Business rules people can read | Expressions and scripts; no decision tables | Medium |
| Start on a schedule or an event | Both modelled in `TriggerDefinition`, neither runs. Webhooks work | Medium |
| A designer for non-developers | The designer exposes ports, expressions, JSON and code | Large |
| Integrations, retries, scripting, live monitoring, secrets | Good | None: this is what to reuse |

## Option A: extend DotFlow

| Phase | What | Size |
| --- | --- | :-: |
| A0 | Merge the clustering branches. Allow checkpoints without a cluster | M |
| A1 | Published workflow versions that can't change; every run records its version | M |
| A2 | Append-only audit log: definition changes, starts, cancels, settings, access | M |
| A3 | Durable waiting: a module returns a `WaitRequest` (like `LoopRequest`), the node becomes `Waiting`, the run is checkpointed and leaves memory, and a message or timer brings it back | L |
| A4 | Human tasks: assignment, claim, inbox, forms, deadlines, escalation | L |
| A5 | User and group identities, permissions per workflow, separation of duties | M |
| A6 | Simplified designer: business steps, hidden technical settings, decision tables, test scenarios | L |
| A7 | Scheduler and event triggers ([phase 4.5](../../../phases/Phase4-Production.md)) | M |

Sizes are relative (S, M, L), not time estimates.

### Where it goes against the current design

1. **One visit per node.** An executor keeps completed, failed and skipped nodes as sets, and one output per node. Going back
   to an earlier step needs an identity per visit in routing, `{{node.port}}` references, checkpoints and history.
2. **Waiting inside constructs.** A loop, parallel block, try/catch or transaction in progress isn't checkpointed, so an
   approval inside a loop or a parallel branch couldn't wait safely. "Finance and Legal approve in parallel" is a basic
   business process.
3. **Runs stay in memory.** Clustering keeps an unfinished run in memory on purpose (D4). Thousands of requests that each
   wait a week need the opposite.
4. **History isn't the truth.** State lives in the executor and history is a copy that may miss entries. An audit trail has to
   be the record that the state comes from.
5. **Two audiences, one designer.** Every simplification for a BA is a setting hidden from a developer.

Points 1 to 3 change `WorkflowExecutor` (3,244 lines), `SubGraphExecutor` (1,406) and the checkpoint format: the code that the
findings remediation and clustering work has just made reliable.

## Option B: a separate process solution

A new solution owns the process: state, people, waiting, rules, versions and audit. When a step is automated, it starts a
DotFlow workflow and waits for the result.

| | A: extend DotFlow | B: new solution + DotFlow |
| --- | --- | --- |
| First useful result | Sooner for a single approval (A0 to A3) | Later: needs its own store, API and UI shell |
| Long waits, going back, parallel approvals | Retrofit to the core | Designed in from the start |
| Audit | Added beside the state | The state is derived from it |
| Non-developer experience | Compromise in one designer | Its own UI and vocabulary |
| Risk to existing DotFlow users | High | Low |
| Things to run and secure | One system | Two systems, one link between them |
| Duplicate work | Little | Some: sign-in, definition storage, UI shell |

B's real costs are the second system and the link between the two. That link must not lose a result or start a job twice, which
DotFlow can't promise today.

## DotFlow changes worth making either way

| # | Change | Why |
| --- | --- | --- |
| P1 | Published, unchangeable workflow versions; the run stores its version; start a given version | Needed to explain an old run |
| P2 | Save a run's final outputs | `ExecutionRecord.Outputs` exists but the engine never fills it: `CreateExecutionAsync` is called without outputs, and `UpdateExecutionStatusAsync` has no parameter for them. Only node outputs are stored |
| P3 | Idempotency key on "execute" | A caller that retries after a timeout must not start a second run |
| P4 | Reliable completion notice (stored first, then delivered with retries) | SignalR events are lost if nobody is connected |
| P5 | Correlation id and "on behalf of" user on a run | Links a run to a request and a person |
| P6 | Audit log for definition changes | Saving currently keeps no author and no previous version |

P1 to P5 are what plan 12 needs from DotFlow. P1 and P6 are also phases A1 and part of A2, so this is a safe place to start.

## Before building B: check existing products

**Done on 2026-12-27:** [cases and products](12a-cases-and-products.md). What follows is the state before.

Elsa Workflows and Workflow Core (.NET libraries), Camunda (BPMN, human tasks, decision tables) and Temporal (durable code
workflows) cover parts of this. I haven't compared their current features or licences. If one fits, "existing product +
DotFlow for automation" could replace most of plan 12. Use plan 12's first process as the test for each candidate.

## Decisions

By the owner on 2026-12-27.

| # | Question | Decision |
| --- | --- | --- |
| Q1 | Which real cases come first? | Import approval and release approval (automations), purchase request and onboarding (processes), all [written down](12a-cases-and-products.md#the-cases) |
| Q2 | Who will use it: your own organisation, customers, or open-source users? | Open-source users first, with good docs. Use inside a company and with customers must be easy to add later |
| Q3 | Is there a formal audit requirement (SOX, GxP, ISO 27001...)? | Perhaps. So it is an option: a strict mode on top of a trail that is always on |
| Q4 | Build the process solution, or adopt a product? | Build our own. Products were compared to learn from them, with UX in view |
