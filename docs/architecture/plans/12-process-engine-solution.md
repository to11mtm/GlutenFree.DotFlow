# Plan 12: a business process solution on top of DotFlow

**Status:** proposal, 2026-12-19. This is the process half of [plan 11](11-business-process-options.md), which has the
comparison, the overall order and the DotFlow half. **What it needs from DotFlow (P1 to P5 and the wait node) is built since** (2026-12-27);
of this plan itself, nothing is. **The owner decided on 2026-12-27 to build it**, for open-source users first. The cases, the product
comparison and what they change here are in [12a](12a-cases-and-products.md); where the two differ, 12a wins. "The process solution" is a placeholder name.

## Goal

People who don't write code can design, test, run and explain a business process. At any time, anyone with access can answer:
where is this request, who has to act, what happened, and why.

**Not in scope:** data pipelines, streaming, scripting and connectors (DotFlow does those), full BPMN 2.0, document management.

## Who it is for

| Role | Needs to | Gets |
| --- | --- | --- |
| Business analyst | Design and change a process | Step designer, form builder, decision tables, plain-language comparison of versions |
| QA | Prove that it behaves | Test scenarios, simulated time and automation, coverage of paths |
| Product owner | Approve changes, see performance | Publish approval, dashboard of volumes, durations and overdue work |
| Participant | Do their part | Inbox, form, history of the request |
| Auditor | Check what happened | Read-only trail, export, the version that applied |
| Developer | Connect systems | DotFlow workflows with a declared contract |

## Vocabulary

These words appear in the UI, the API and the code.

| Term | Meaning |
| --- | --- |
| **Process** | A design, with numbered versions: draft, in review, published, retired |
| **Request** | One running instance of a published version, with a readable number such as `PR-2041` |
| **Step** | A place in the process. Each visit has its own number, so a step can be done twice |
| **Task** | Work for a person or group: a form, a deadline, possible outcomes |
| **Rule** | A decision table: inputs, rows, result |
| **Automation** | A step that runs a DotFlow workflow |

## Architecture

```mermaid
flowchart LR
    UI["Web UI<br/>designer · inbox · dashboard"] --> API[Process API]
    API --> CORE["Process core<br/>(pure: state + command → events)"]
    CORE --> DB[("Postgres<br/>events · outbox · timers · read models")]
    W["Workers<br/>timers · outbox · read models"] --> DB
    W -- "start run (idempotency key)" --> DF[DotFlow]
    DF -- "run finished" --> API
    DF --> SYS[ERP, mail, databases]
```

| Decision | Choice | Reason |
| --- | --- | --- |
| D1 Source of truth | An append-only event stream per request; state is derived from it | The audit trail can't disagree with the state |
| D2 Core | Pure functions: `Decide(state, command) → events` and `Apply(state, event) → state` | Easy to test, and the same code runs simulations |
| D3 Waiting | A waiting request is only rows in the database: no actor, no memory | Thousands can wait for weeks, and restarts don't matter |
| D4 Concurrency | Append only if the stream is still at the expected version | Two people can't both decide one task |
| D5 Side effects | Written to an outbox in the same transaction as the events, delivered afterwards with retries | Nothing is lost or sent for a decision that wasn't saved. Delivery can repeat, so receivers need the key |
| D6 Timers | A table that workers poll and lock by row | Survives restarts, works with several workers |
| D7 Versions | Published versions never change; a request stays on its version | Old requests stay explainable |
| D8 Store | Postgres; SQLite for tests, demos and one small server ([decided later](12c-task-service.md#sqlite)) | One transaction covers events, outbox and timers. DotFlow's many providers cost a lot of work |
| D9 Link to DotFlow | HTTP API only, no shared assemblies or tables | Each can be released and replaced separately |
| D10 Akka.NET | Not used at first | With D3 there is no live state for an actor to hold |

### Task service

Built first, because DotFlow automations use it as well (plan 11). It is a module of this solution with its own API, not a third
system.

- It owns tasks, assignment, claiming, the simple form, deadlines, escalation, delegation, the inbox and the audit of decisions.
- A caller creates a task with an idempotency key, the people, the outcomes and an address to signal. It can be the process core
  or a DotFlow run; the task service doesn't care which.
- The answer is saved first, then delivered through the outbox with retries. Signals go only to configured addresses.
- A cancelled run or request withdraws its open tasks.
- Every task links to where it came from, so one inbox covers both kinds.

Decisions D1 to D8 apply to it, with one event stream per task. It proves them on something small before the process core.

### Process model

Keep it smaller than BPMN: **start, task, approval, rule, automation, wait** (time or message), **parallel** (all or first)
and **end**. Arrows may go back to earlier steps. Validation reports steps that can't be reached, paths without an end,
parallel branches that never join, and tasks nobody can do.

### Automation steps

1. The outbox starts a fixed version of a DotFlow workflow, with the step visit as idempotency key and correlation id.
2. DotFlow reports the end of the run. A slow check for overdue runs covers a lost message.
3. Declared outputs become request data. A failure follows a path the BA drew, or creates a task for an operator. It never
   leaves the request stuck without an owner.

This needs P1 to P5 from [plan 11](11-business-process-options.md#dotflow-changes-worth-making-either-way). Until P3 and P4
exist, a prototype can poll, but it could start a run twice.

## Auditability

Every event records: time, person, who they acted for, action, reason or comment, data before and after, process version, and
the rule row that matched.

- **Nothing is edited.** A correction is a new event. The application's database account can't update or delete events.
- **Tampering shows.** Each event includes a hash of the one before it. Someone with full database access could rebuild the
  chain, so the latest hash is regularly stored outside the database if that matters (Q3).
- **Separation of duties:** "the requester can't approve" and "a different person from step X" are settings on a step. The
  author of a version can't be the only one to publish it.
- **Delegation and admin actions** are ordinary events, visible in the request's history.
- **Personal data** is kept apart from the events and referenced by them, so it can be erased without breaking the trail.
- **Export** of one request: timeline, forms, decisions and the process version, readable without the system.

Sign-in is always required, through OpenID Connect with groups from the company directory. *Changed 2026-12-27:* an installation can
also run without sign-in, for trying it out; its answers are stored as not verified ([12c](12c-task-service.md#sign-in)).

## Usable without code

- **Designer:** steps in business words, a panel that asks questions ("Who does this?", "By when?", "What if they're late?").
  No ports, JSON or expressions.
- **Rules:** decision tables, with warnings for gaps and overlapping rows. Simple conditions are built from lists.
- **Forms:** fields with types and validation; visibility and read-only per step.
- **Automation catalogue:** developers publish a DotFlow workflow with a name, description, inputs and outputs. BAs choose from
  that list and never see the workflow.
- **Test scenarios:** given this data and these decisions, expect this path. Time is simulated and automations return sample
  results. Scenarios run before publishing, and a failing one blocks it.
- **Version comparison** in sentences: "Approval limit changed from 5,000 to 10,000."

Test this with real BAs from the mock-up in milestone 0 on. It is the riskiest assumption in the plan, and code review can't check it.

## What to take from DotFlow

| | |
| --- | --- |
| **Use as is** | The running product, for every automated step |
| **Copy and adapt** | Canvas pan, zoom and undo from the designer; Data Protection key handling; distributed lock and ownership tests from the clustering branch; the paging and problem-details conventions of the API |
| **Keep as lessons** | A row per visit, never one per step; fail when something is missing, never pretend success; conditional writes for ownership; contract tests that run against the real store, because in-memory fakes hide differences |
| **Leave behind** | The executor actors, modules and ports, scripting, several storage providers, LanguageExt types in stored or public models |

## Milestones

The four cases and which milestone each proves: [12a](12a-cases-and-products.md#the-order). First process: **purchase request.** Submit a form → a rule checks the amount → the manager approves, rejects or sends it back
→ above a limit, Finance and Legal approve in parallel → DotFlow creates the order → end. An unanswered approval escalates
after two days.

| # | Delivers | Done when |
| --- | --- | --- |
| 0 | Four real cases and a product comparison ([done](12a-cases-and-products.md)); clickable [mock-up](../mockups/process/README.md) of inbox, task, request and designer (built, not tried yet) | A few people, two BAs among them, have tried the mock-up with the four cases |
| 1 | **Task service:** event store, timers, outbox, sign-in, simple forms, inbox, [templates](12b-templates.md) for what people see. Design: [12c](12c-task-service.md) | A DotFlow workflow waits for an approval from the inbox; restarting either system loses and repeats nothing (needs P3, P5 and the wait node from plan 11) |
| 2 | Process core and API; process defined in a file | The purchase request runs through every path, with a simulated automation; killing the process at any point loses and repeats nothing in the core |
| 3 | Full forms, request history, parallel approvals in the inbox | Real people complete a request without help |
| 4 | DotFlow link for automation steps (needs P1 to P5) | Restarting either system during an automation gives exactly one run and one result |
| 5 | Designer ([requirements](12d-designer-requirements.md)), rules, versions, publish approval | A BA changes the approval limit and publishes it without a developer |
| 6 | Test scenarios and simulation | A QA finds a deliberately planted mistake before publishing |
| 7 | Audit export, dashboards, retention, separation of duties | An auditor can explain a finished request from the export alone |

Milestone 1 completes the "automation with an approval" case, and the work can stop there. Milestone 2 is the go/no-go point for
the process engine, and milestone 5 for the idea that BAs can work alone. If milestone 5 fails,
the engine is still useful with developers as designers.

## Risks

| Risk | Response |
| --- | --- |
| BAs still need developers | Mock-up in milestone 0, measured test in milestone 5 |
| It grows towards full BPMN | A new step type needs two real processes that can't be built without it |
| A published process has a mistake and requests are running on it | Version 1: cancel and restart with the same data. Moving running requests to a new version comes later, as an audited action |
| Changing event formats later | Version numbers on events from the first day; old streams are kept as test data |
| A process gets built in DotFlow, or an automation in the process solution | The "which one to use" rule in plan 11; DotFlow rejects waits inside loops and parallel blocks |
| Two systems to run | One deployment package; one status page that shows both |

## Open questions

| # | Question | Suggested answer |
| --- | --- | --- |
| Q1 | Same repository or a new one? | **Decided 2026-12-27: this one,** in the folder `process`. D9 is kept by a test: no project of one side may use one of the other |
| Q2 | UI technology? | Blazor, as in DotFlow, unless the team prefers otherwise. Forms and inbox must work on a phone |
| Q3 | Is the hash chain needed? | Decide with the audit requirement (plan 11, Q3). Adding the field from the start is cheap |
| Q4 | Several organisations in one installation? | Not in version 1, but put a tenant id on every row |
| Q5 | E-mail approvals? | Notifications with a link at first. Approving by reply makes identity hard to prove |
| Q6 | Import or export BPMN? | Not in version 1. Keep step types easy to map |
