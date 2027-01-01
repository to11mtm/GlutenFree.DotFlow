# Remediation plans

Fix plans for the findings verified in
[`../README.md#findings-at-a-glance`](../README.md#findings-at-a-glance). Each finding was reproduced
by a red test in [`Workflow.Tests/Findings/`](../../../Workflow.Tests/Findings/README.md) on
2026-09-29 before any plan was written.

Each plan states, per finding: the evidence (with the guard test), the root cause, the options with
trade-offs, a recommendation, acceptance checks, and blast radius. **Plans 01 to 10, 13, 14 and 16 are built**; 11 and 12 are
decided and in progress; 15 is accepted and in progress.

| Plan | Covers | Severity |
| --- | --- | --- |
| [01 — Script sandbox](01-security-sandbox-remediation.md) | JS CLR interop (§9.1), C# reflection bypass (§9.2) | Security / High |
| [02 — Engine lifecycle](02-engine-lifecycle-remediation.md) | loop done-port skip (§12.9), SignalR completion events (§12.1), executor never stops (§12.2), body retry (§12.4), stub module (§12.5), cancel (§12.3), UseErrorHandler (§12.7) | High / Medium |
| [03 — Binding & variables](03-binding-and-variables-remediation.md) | non-adjacent refs (§10.1), variable shadowing (§10.2), loop-body writes (§10.3), secrets in history (§10.6) | Medium / Low |
| [04 — Streaming & spill](04-streaming-and-spill-remediation.md) | pinned version in region (§9.4), spill cleanup w/o history (§9.6), + documented-only streaming items | Medium / Low |
| [05 — Modules & plugins](05-modules-and-plugins-remediation.md) | active-exec count (§9.3), ValidateConfiguration (§9.4), package extra modules (§9.7) | Medium / Low |
| [06 — Outbound HTTP policy](06-outbound-http-policy.md) | script/HTTP-module SSRF (04 §9.6, Stage 7.3): modes, channels, metadata switch, setup screen | Medium |
| [07 — Module package signing](07-module-package-signing.md) | signed module packages, trusted publishers (Stage 7.4) | Medium |
| [08 — Secrets at rest](08-secrets-at-rest.md) | encrypted write-only secret variables, Data Protection key storage | Medium |
| [09 — Run-after edges](09-run-after-edges.md) | sequencing into modules without feeding data (found fixing the stale samples) | Medium |
| [11 — Business processes: options](11-business-process-options.md) | covering both approvals in automations and long processes: a wait in DotFlow, one shared task service, a process solution | Decided; steps 1 and 2 built |
| [12 — Business process solution](12-process-engine-solution.md) | the process solution: task service, architecture, audit, non-developer use, milestones | Decided; milestone 0 in progress |
| [12a — Cases and products](12a-cases-and-products.md) | four real cases, comparison with Elsa, Camunda and others, UX principles, what changes in plan 12 | Milestone 0 |
| [12b — Templates](12b-templates.md) | a small template language for what people see in tasks, requests and e-mails; shared parts | Built |
| [12c — Task service](12c-task-service.md) | milestone 1: tasks, types, events, delivery, sign-in, steps S1 to S8 | Accepted; S1 to S8 built. Not tried by anybody but its makers yet |
| [12d — Designer requirements](12d-designer-requirements.md) | what the process designer and the template designer have to do, by number, and how it is checked | Requirements |
| [13 — Run groundwork](13-run-groundwork.md) | definition revisions, audit log, run record first, outputs, idempotent start, completion notices | Built |
| [14 — Durable wait](14-durable-wait.md) | a node that waits for an answer or a deadline without using memory, through restarts and upgrades | Built (W1 to W6) |
| [15 — Answer triggers](15-answer-triggers.md) | continuing a waiting run from a custom UI, a webhook, NATS, AWS or later a SQL table: types that say who may answer, keys, one answer service, listeners; why no broker is needed | Accepted; T0 to T4 built, T5 begun |
| [15a — Approvals and triggers](15a-approvals-and-triggers.md) | one approval step instead of three; messages from webhooks, SQS/SNS, NATS and later SQL tables that start or resume a workflow; defaults and warnings | Accepted; T1 to T4 built, T5 begun |
| [16 — SQL Server](16-sql-server.md) | a persistence provider for SQL Server: how locks, upserts, tags and text columns work there | Built |

## Coverage

Every **confirmed** finding now has a plan. Cross-cutting threads to keep in mind while scheduling:

- **Sub-graph parity** — [§12.4 body error handling](02-engine-lifecycle-remediation.md) and
  [§10.3 body variable writes](03-binding-and-variables-remediation.md) (and
  [§9.5 regions in bodies](04-streaming-and-spill-remediation.md)) are all "`SubGraphExecutor` should
  behave like `WorkflowExecutor`." Do them as one extraction, not three.
- **Terminal events** — [§12.1](02-engine-lifecycle-remediation.md) unblocks
  [§9.3 active-exec count](05-modules-and-plugins-remediation.md); and the broadcast must redact
  [§10.6 secrets](03-binding-and-variables-remediation.md).
- **Supply chain** — [§9.1/§9.2 sandbox](01-security-sandbox-remediation.md),
  [§9.5 strong-name, §9.6 SSRF](01-security-sandbox-remediation.md#related-not-in-this-plan), and
  [§9.7 package module ids](05-modules-and-plugins-remediation.md) form one "script/plugin trust"
  story.
- **Loop done-port (§12.9)** blocks a clean §10.3 test — do it first.

## Workflow

1. Reproduce with a `Category=Finding` test (done).
2. Write / update the plan here.
3. Implement behind that test plus the existing suite.
4. On landing: delete the finding test (or drop its `Finding` trait to keep it as a regression test)
   and remove the row from `../README.md`.
