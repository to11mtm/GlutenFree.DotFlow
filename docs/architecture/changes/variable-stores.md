# Variables and node ids: four problems in the stores

| Problem | Where | Now |
| --- | --- | --- |
| Two writes of one variable at the same time could fail, or both get the same version | SQLite, Postgres, NATS | Each write is kept and has its own version |
| The version number stopped at 65 | NATS | It goes on counting. Only the last 64 versions are kept, as before |
| A step whose id has a space or a letter such as `ö` got no record in the history, and a variable with such a name couldn't be saved | NATS | Any characters work |
| Purging a workflow left the variables of its runs behind, and in SQLite its own too | SQLite, Postgres | They are removed with it |

## Writes at the same time

A new version is the highest one plus one. Two writers could read the same highest version.

```mermaid
sequenceDiagram
    participant A as Writer A
    participant S as Store
    participant B as Writer B
    A->>S: take the turn for this variable
    B->>S: take the turn
    Note over B,S: waits
    A->>S: highest version is 4, write 5
    A->>S: commit
    B->>S: highest version is 5, write 6
```

| Store | How writers take turns |
| --- | --- |
| SQLite | The transaction takes the write lock before it reads |
| Postgres | An advisory lock on scope and name, until the commit. Writers of other variables don't wait. Lock and row go to the server in [one round trip](linq2db-postgres-sqlite.md#variables-in-postgres) |
| NATS | The write only goes through if nobody wrote since the read. Otherwise it reads again |

## Names in NATS

NATS keys take only ASCII letters, digits and `- / _ = .`. Every other character is now stored as `=` and two hexadecimal digits per UTF-8 byte, so
`my step` becomes `my=20step`. Names that worked before keep their keys, so nothing has to be converted. The only exception is a variable whose name
has `=` followed by two digits or capital letters from A to F, such as `a=3D`: set it again.

## What stays as it was

- **Rows that a purge left behind earlier** aren't removed. With history in another database, the store can't tell them from those of runs that exist.
- **Old global variables with the same version twice** keep their rows. The later one counts, and the next write gets a new version.
- **In NATS** a purge still keeps the runs and variables.
- During a rolling update, a server with the older version doesn't take turns yet.

There is no migration and no new setting.

## Tests

[VariableStoreContract](../../../Workflow.Tests/Persistence/VariableStoreContract.cs) runs against SQLite, Postgres and NATS. `A_node_id_can_have_any_characters` is in
[ExecutionRecordContract](../../../Workflow.Tests/Persistence/ExecutionRecordContract.cs).
