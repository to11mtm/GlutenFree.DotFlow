# Errors of any length on Postgres

On Postgres, a run that failed with an error of more than 4,000 characters never ended. It stayed `Running`, although nothing ran any more.

## What went wrong

`executions.error` and `execution_nodes.error` were `VARCHAR(4000)`, and nothing shortens an error. The end of a run is
[written until it is saved](g3-run-record.md), so the same write failed again and again.

```mermaid
sequenceDiagram
    participant X as WorkflowExecutor
    participant P as Postgres
    X->>P: EndExecutionAsync (Failed, a long error)
    alt before: VARCHAR(4000)
        P-->>X: 22001, value too long
        Note over X,P: again after 1 to 30 seconds, without end
    else now: TEXT
        P-->>X: Ended
    end
```

The record of the failed node was lost too: it is written only once. SQLite and NATS have no such limit.

## What changed

| Area | Change |
| --- | --- |
| Database | Postgres migration 015: both columns are `TEXT`. Postgres doesn't rewrite the tables for it. SQLite needs nothing |
| Behaviour | The whole error is kept, in history and in the [completion notice](g6-completion-notices.md) |

- **Runs that are stuck already** aren't repaired by the migration. The restart that applies it ends them: without a cluster as "the process
  stopped", in a cluster through recovery, which resumes them if the workflow has `resumeOnFailover`. Their real error is only in the server's log.
- **Older servers** can go on using the database during a rolling update.
- **Undoing the migration** cuts errors to 4,000 characters.

## Tests

- [ExecutionRecordContract](../../../Workflow.Tests/Persistence/ExecutionRecordContract.cs): `An_error_of_any_length_can_be_recorded`, for every store.
- [ExecutionRecordStoreTests](../../../Workflow.Tests.Integration/Persistence/ExecutionRecordStoreTests.cs): the migration, up and down, on a database with runs.
