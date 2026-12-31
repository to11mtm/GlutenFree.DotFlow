# Plan 12, milestone 0: cases and products

**Status:** 2026-12-27. The input for building our own process solution ([plan 12](12-process-engine-solution.md)): four real cases, what
existing products do with them, and what we take from that. The owner decided to build our own, so the products are here to learn from.
Product facts come from their documentation, licences and source code on that day; nothing was installed or tried. "?" means not found.

## Decisions of the owner (2026-12-27)

| Question | Decision | What follows |
| --- | --- | --- |
| Who uses it? | Open-source users first. Use inside a company and with customers must stay easy to add | Installs quickly, works with any sign-in provider, good docs. A tenant id on every row from the start |
| Formal audit? | Perhaps, so it must be an option | The append-only trail is always on. A stricter mode adds what a standard asks for, without changing stored events |
| Build or adopt? | Build. Compare first, with more than one case, and with UX in view | This page |
| Which cases? | All four below | They decide the milestones |

## The cases

### 1. An import needs approval (automation)

```mermaid
flowchart LR
    A[File arrives] --> B[Compare with<br/>current data]
    B --> C{"More than<br/>1,000 rows change?"}
    C -- no --> L[Load]
    C -- yes --> T{{"Data owner decides<br/>2 days"}}
    T -- approve --> L
    T -- reject --> R[Archive, tell the sender]
    T -- no answer --> E[Remind, then ask<br/>the deputy]
    E --> T
```

- **The approver needs:** how many rows are added, changed and removed, a few examples, and the previous import to compare with.
- **What must not go wrong:** loading something other than what was approved. If the file or the target changed since, the approval is void.

### 2. A release or a changed setting (automation)

```mermaid
flowchart LR
    A[Build is ready] --> B[Tests] --> T{{"2 of 5 approvers,<br/>not the author"}}
    T -- approved --> W{Release window?} --> D[Deploy] --> C[Check]
    T -- rejected --> X[Close]
    C -- fails --> RB[Roll back, tell all]
```

- **The approver needs:** what changed since the last release, test results, who asked, when it goes live.
- **What must not go wrong:** the author approves alone; one person counts twice; the approval covers a later build.

### 3. A purchase request (process)

```mermaid
flowchart LR
    F[Form] --> R{Amount?}
    R -- small --> O[Order]
    R -- larger --> M{{Manager}}
    M -- "send back" --> F
    M -- approve --> P{Above the limit?}
    P -- no --> O
    P -- yes --> FI{{Finance}} & LE{{Legal}}
    FI & LE --> J{Both approve?}
    J -- yes --> O
    J -- no --> N[Rejected, with reason]
```

- **The approver needs:** the request, budget left, earlier requests to the same supplier, what others said.
- **What must not go wrong:** the requester approves; a changed amount keeps old approvals; nobody knows where the request is.

### 4. A new colleague, or access to a system (process)

```mermaid
flowchart LR
    H[HR enters<br/>name, role, start date] --> A{{Manager<br/>confirms access}}
    A --> I{{IT: laptop}} & AC[Accounts,<br/>by DotFlow] & FA{{Facilities: badge}}
    I & AC & FA --> C{{Checklist complete<br/>before the first day}}
    C --> D{{"New colleague confirms<br/>(has no account yet)"}}
```

- **Those involved need:** only their own part; HR needs the whole picture.
- **What must not go wrong:** one late task goes unnoticed until the first day; access is given that nobody approved.
- The list of tasks **depends on the role**, and deadlines count **back from a date**.

## What the cases need

| Need | 1 | 2 | 3 | 4 | Plan 12 had it? |
| --- | :-: | :-: | :-: | :-: | --- |
| Decide with a reason or comment | ● | ● | ● | ● | Yes |
| **Show what is decided about in the inbox**, prepared by the caller | ● | ● | ● | ● | **Only as "simple form"** |
| **The approval belongs to exactly this content**, and is void if it changes | ● | ● | ● | | **No** |
| Remind, escalate, deputy during absence | ● | ● | ● | ● | Yes, without absence |
| **Several people on one task:** the first, all, or 2 of 5 | | ● | | | **No** (only parallel steps) |
| The requester can't approve | ○ | ● | ● | ● | Yes, in milestone 7: **too late** |
| Send back and change | | | ● | | Yes |
| Different tasks at the same time, then join | | | ● | ● | Yes |
| **A list of tasks that depends on the data** | | | | ● | **No** |
| Deadline counted back from a date | | | | ● | **No** |
| "Where is my request?" for the requester | ○ | ○ | ● | ● | Yes |
| **Somebody without an account does one step** | | | ○ | ● | **No** |

● needed, ○ useful

**Cases 1 and 2 need only the task service** and DotFlow's wait, which already takes the answer
([W6](../changes/w6-signal-address.md)). Plan 15 isn't required for them.

## Products

| Product | Licence | People's work | Who designs |
| --- | --- | --- | --- |
| **Elsa 3** (.NET) | MIT | User tasks since 3.9 (October 2026): claim, release, assign, due date and timeout, guests by invitation, append-only history, inbox views in Studio | Developers and technical users: flowchart, state machine, BPMN |
| **Workflow Core** (.NET) | MIT | An extension: a question for one user or group with options. No inbox | Developers, in code |
| **Camunda 8** (Java) | Source available; **production needs a paid licence** since 8.6 | Tasklist: queue beside details, form, priority, due and follow-up date, process diagram | BPMN analysts, developers |
| **Flowable, Operaton** (Java) | Apache 2.0 | Tasks and a task app. Flowable sells a larger edition; Operaton continues Camunda 7 | BPMN analysts, developers |
| **Temporal** | MIT | None: a signal and a timer. The approval screen, rights and notifications are yours to build | Developers, in code |
| **n8n** | Own licence: internal business use, no commercial redistribution | Sends a message with buttons and waits | Technical users |
| **Power Automate** | Commercial service | Approve from mail, Teams or a portal; first, all, or in sequence; reassign; own answers. **A flow ends after 30 days** | Office users |
| **GitHub environments** | Commercial service | One of up to six reviewers lets a deployment go on; self-review can be forbidden. No "2 of 5" | Developers |

### Against the cases

| | 1 Import | 2 Release | 3 Purchase | 4 Onboarding |
| --- | --- | --- | --- | --- |
| **Elsa** | Yes, with a form provider of your own | One person per task: "2 of 5" must be built from several tasks | Possible, but sending back, comments and delegation are left to you | Guests yes; the overview of a request ? |
| **Camunda 8** | Yes, licence for production | Yes, with modelling | Yes, its home ground | Yes, its home ground |
| **Temporal, Workflow Core** | Everything people see is yours to build | Same | Same | Same |
| **Power Automate** | Yes | "All" or "first", not "2 of 5" | Yes, within 30 days | Hard: longer than 30 days |
| **GitHub** | | Yes for one reviewer | | |

**Elsa is the closest**, and much closer than when plan 11 was written: same platform, a free licence and a carefully designed task
module. Its own specification leaves out, for now: tasks without a workflow, a form builder, drafts, comments, attachments,
delegation, saved filters and tasks with several answers. Our cases need most of these. Its inbox is part of a tool for developers.

**So where is our place?** Not another engine with a task list. The gap is what people *see*: an inbox where one can decide in
a minute, a request anybody can follow, and a design a business analyst can change. It is free, and works for DotFlow, a pipeline or
any other system that can call a URL.

## UX: what to take, what to avoid

| # | Principle | Seen at | For us |
| --- | --- | --- | --- |
| U1 | **Everything needed to decide is on one page** | ServiceNow says approvers decide faster and better when the details are in the inbox. Camunda shows a raw variable list if a task has no form, which confuses newcomers | The caller sends a prepared summary: headline, key figures, a table, links. There is always a readable default |
| U2 | **List on the left, task on the right** | Camunda, Elsa | The same; on a phone one after the other |
| U3 | **Decide where people already are** | Power Automate: mail, Teams, portal | First a mail with a link to the task. Buttons in mail later: they need one-time tokens for one recipient |
| U4 | **The button says what happens** | Power Automate: own answers | "Load 4,212 rows", not "Complete". A rejection asks for a reason |
| U5 | **The team's tasks too, not only my own** | Asked for in Camunda's forum | Three views: mine, my groups', done. Saved filters later |
| U6 | **Absence is a setting, not an emergency** | Microsoft's approvals kit: deputy between two dates | Each person sets a deputy. History shows both names |
| U7 | **"Where is it?" without a diagram** | Kissflow: steps instead of a notation | A line of steps: done by whom, now with whom, what comes next. No BPMN symbols for participants |
| U8 | **A designer in business words** | Kissflow: add a step, a parallel branch, a condition, "send back to". Studies found the many BPMN symbols too much for people without training | A vertical list of steps with branches, and questions in a side panel. Import and export of BPMN later, if somebody asks |
| U9 | **What isn't mine to see isn't shown before I take the task** | Elsa: candidates see a safe summary, and the content only after claiming | A setting per task type: open to the group, or only after claiming |
| U10 | **The server says which buttons there are** | Elsa: allowed actions come with the task | The same. The page never guesses rights |
| U11 | **Keyboard, screen reader, phone** | Elsa checks this per feature | Acceptance check of every screen, not a later step |

**To avoid:** a time limit for the whole process (Power Automate), a price tag at the step to production (Camunda), and a tool for
developers with an inbox as a side entrance.

## What changes in plan 12

1. **Milestone 1 (task service) gets more**, because cases 1 and 2 stand or fall with it:
   - a prepared summary with each task (U1), and a **fingerprint of the content**. The answer carries it back, and the caller refuses to go on if its content changed;
   - *first*, *all* or *n of m* answers on one task, each person once;
   - "not the requester" and "not the same person twice", moved up from milestone 7;
   - reminder, escalation and deputy; comments; mail with a link.
2. **Milestone 3 or later:** task lists that depend on data, deadlines counted back from a date, and guests for one step.
3. **Easy to try:** one command starts everything (a compose file with Postgres, DotFlow and the solution) with the import case as example.
4. **Sign-in for open source:** any OpenID Connect provider, **and** built-in accounts for small installations. Plan 12 had only the first,
   which makes trying it out hard. *(Later extended: [12c](12c-task-service.md#sign-in).)*
5. **Audit as an option:**

| Always | Strict mode, per installation |
| --- | --- |
| Append-only events, who decided for whom, reason, content and its fingerprint, version | Hash chain with its latest value stored elsewhere |
| Export of a request | Sign in again when deciding |
| "Not the requester" | Retention periods that administrators can't shorten; publishing needs a second person |

   The fields for strict mode are there from the first day. So it can be switched on later, and counts from then on. Which standard needs
   what has to be checked when somebody names one.

6. **Company and customers later:** tenant id on every row and in every query, people as references (`provider`, `type`, `id`, as Elsa does)
   and not as own accounts, and a look and language that can be changed. Not built now: managing tenants, billing.

### The order

| Milestone | Case that proves it |
| --- | --- |
| 0 | Mock-up of inbox, task, request and designer, tried by a few people with all four cases |
| 1 Task service | **1 Import and 2 Release**, with DotFlow and unchanged engine |
| 2, 3 Process core, forms, requests | **3 Purchase** |
| 4 DotFlow steps, data-dependent task lists, guests | **4 Onboarding** |
| 5 to 7 Designer, tests, audit | All four, changed by a business analyst |

## Still open

| # | Question | Suggested answer |
| --- | --- | --- |
| O1 | Same repository or a new one? | **Decided 2026-12-27: this one,** in its own folder [process](../../../process/README.md). A test keeps the two apart |
| O2 | Built-in accounts besides OpenID Connect? | **Decided: all kinds,** also Active Directory and none ([12c](12c-task-service.md#sign-in)) |
| O3 | Postgres only? | **Decided: SQLite too,** for tests and demos ([12c](12c-task-service.md#sqlite)) |
| O4 | Which licence? This repository has none yet, and without one others have no right to use or change it | MIT or Apache 2.0. Apache adds a patent clause; Elsa uses MIT, and so does the header text in `stylecop.json` |

## Sources

Read on 2026-12-27.

- **Elsa:** [user tasks](https://github.com/elsa-workflows/elsa-core/blob/main/core/docs/user-tasks.md),
  [specification](https://github.com/elsa-workflows/elsa-core/blob/main/core/docs/specs/013-user-tasks/spec.md),
  [release 3.9.0](https://github.com/elsa-workflows/elsa-core/releases/tag/3.9.0), [documentation](https://docs.elsaworkflows.io/)
- **Workflow Core:** [user steps](https://github.com/danielgerlag/workflow-core/tree/master/src/extensions/WorkflowCore.Users)
- **Camunda:** [licensing](https://camunda.com/blog/2024/10/camunda-licensing-what-you-need-to-know/),
  [licences by component](https://docs.camunda.io/docs/reference/licenses/),
  [Tasklist](https://docs.camunda.io/docs/components/tasklist/userguide/using-tasklist/). Forum remarks come from search results
- **Flowable:** [repository](https://github.com/flowable/flowable-engine). **Operaton:** [repository](https://github.com/operaton/operaton)
- **Temporal:** [approval pattern](https://docs.temporal.io/design-patterns/approval)
- **n8n:** [licence](https://github.com/n8n-io/n8n/blob/master/LICENSE.md)
- **Power Automate:** [approvals](https://learn.microsoft.com/en-us/power-automate/get-started-approvals),
  [limits](https://learn.microsoft.com/en-us/training/modules/approvals-power-automate/5-issues-limits),
  [absence and deputies](https://learn.microsoft.com/en-us/power-automate/guidance/business-approvals-templates/setup-out-of-office-and-delegation) (from search results)
- **GitHub:** [deployments and environments](https://docs.github.com/en/actions/reference/workflows-and-actions/deployments-and-environments)
- **ServiceNow** [approvals hub](https://www.servicenow.com/docs/r/SogDT~k7ktsbe1ZYegnaLg/saSWVEgyoynW6_RQyZ0Fyg) and **Kissflow**
  [steps](https://community.kissflow.com/t/m1h9qmv/making-a-process-workflow): from search results
- **BPMN and people without training:** [a Spanish case study](https://documat.unirioja.es/descarga/articulo/4335740.pdf) and
  [zur Muehlen and Recker, 2008](https://www.doi.org/10.1007/978-3-540-69534-9_35): from abstracts
