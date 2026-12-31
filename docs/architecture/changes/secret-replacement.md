# Secrets are replaced in one step

A secret keeps no earlier values, so a new one replaces what is stored. That used to be two separate calls to the store: delete, then set. Now
it is one, `IVariableStore.ReplaceVariableAsync`.

| Problem | Now |
| --- | --- |
| A run that started between the two calls read its variables without the secret | It gets the old value or the new one |
| If the second call failed, the secret was lost for good | The old value is still there |
| On NATS, reading all variables could miss one that was being replaced | It is always found |

In a test that changed a secret 100 times while reading it in SQLite, 62 of 713 reads missed it.

## Before

```mermaid
sequenceDiagram
    participant A as Who changes the secret
    participant S as Store
    participant R as A run that starts
    A->>S: delete all versions
    Note over S: there is no secret
    R->>S: read all variables
    S-->>R: without the secret
    A->>S: set the new value
    Note over A,S: if this failed, the secret was gone
```

## Now

```mermaid
sequenceDiagram
    participant A as Who changes the secret
    participant S as Store
    participant R as A run that starts
    A->>S: replace
    activate S
    Note over S: drops the versions and writes the new one,<br/>nobody sees it yet
    R->>S: read all variables
    S-->>R: with the old value
    S-->>A: done
    deactivate S
    R->>S: read again
    S-->>R: with the new value
```

## Who uses it

```mermaid
flowchart TD
    API["API: set a variable"] --> SET
    RUN["Run: Save for future runs"] --> SET["SecretVariableStore"]
    SET --> Q{"Is it secret?"}
    Q -- no --> V["SetVariablesAsync:<br/>one more version"]
    Q -- yes --> E["Encrypt"]
    MARK["A plain variable is marked secret"] --> E
    E --> REP["ReplaceVariableAsync:<br/>only this version"]
    BACK["A secret becomes Not secret,<br/>with its value entered again"] --> REP
```

## How each store does it

```mermaid
flowchart LR
    REP["ReplaceVariableAsync"] --> SQLITE & PG & MS & NATS
    subgraph SQLITE["SQLite: one transaction"]
        direction TB
        L1["Take the write lock"] --> L2["Delete all versions"] --> L3["Insert version 1"] --> L4["Commit"]
    end
    subgraph PG["Postgres: one transaction"]
        direction TB
        P1["Take the variable's<br/>advisory lock"] --> P2["Delete all versions"] --> P3["Insert version 1"] --> P4["Commit"]
    end
    subgraph MS["SQL Server: one transaction"]
        direction TB
        M1["Take the variable's<br/>application lock"] --> M2["Delete all versions"] --> M3["Insert version 1"] --> M4["Commit"]
    end
    subgraph NATS["NATS: one message"]
        direction TB
        N1["Publish version 1 with<br/>Nats-Rollup: sub"] --> N2["The server stores it and<br/>drops what was before"]
    end
```

| Store | Why nobody sees a gap | With other writers |
| --- | --- | --- |
| SQLite | Readers see the change after the commit | They wait for the write lock |
| Postgres | Readers see the change after the commit | They wait for the same lock as in `SetVariableAsync` |
| SQL Server | Readers wait for the commit, or with `READ_COMMITTED_SNAPSHOT` see the change after it. See below | They wait for the same lock as in `SetVariableAsync` |
| NATS | The server stores the new message before it drops the old ones | A `SetVariableAsync` at the same time notices the new revision and reads again |

- **The version is 1 again** after each replacement, as it was with delete and set.
- **Repeating the call** gives the same result. If there was no variable, there is one now.
- **`null` is a value**, as in `SetVariableAsync`.
- **The method has no default** in the interface. One that deletes and sets would bring the gap back without anybody noticing, so each store has to
  say how it does it.

### Reading all variables on SQL Server

`GetAllVariablesAsync` finds the latest version of each variable first, and then its row. Without `READ_COMMITTED_SNAPSHOT`, a replacement can come in between: the
version that was found is gone, and the variable would be missing from the result. The query therefore also returns the names whose row is gone, and
then everything is read again. In a test that did nothing but replace and read, that happened about once in 5,000 reads.

### Reading all variables on NATS

The bucket's `GetKeysAsync` goes through the messages one by one. If the message of a key is replaced meanwhile, the key is missing from the list.
`GetAllVariablesAsync` now asks the stream which subjects it has.

```mermaid
flowchart LR
    subgraph Before
        B1["Go through the messages<br/>of the whole bucket"] --> B2["A replaced one is missed"]
    end
    subgraph Now
        A1["Ask the stream for the<br/>subjects of the scope"] --> A2["Read the latest value of each"]
    end
```

It also no longer reads the keys of other scopes. Deleted variables are in the list too, and are left out when their value is read.

## What stays as it was

- **When two people change a secret at the same time**, the later one counts.
- **Marking a variable secret** reads the current value and then replaces it. A value that somebody sets between the two is replaced as well.
- **Mode and audit** of a secret are in the blob store, not in the same transaction as the value.
- **Dropped means dropped from the store.** Backups, and pages that a database hasn't overwritten yet, can still have earlier values.
- During a rolling update, a server with the older version still deletes and sets.

There is no migration and no new setting.

## Tests

| Test | What it shows |
| --- | --- |
| `A_replaced_variable_has_only_its_new_value` | No earlier version remains; repeated calls, `null`, and no variable before |
| `Who_reads_while_a_variable_is_replaced_never_misses_it` | Read by name, with all others, and as history, during 300 replacements |
| `Of_replacements_and_writes_at_the_same_time_nothing_from_before_the_last_replacement_stays` | Taking turns with `SetVariableAsync` |
| `Who_reads_while_several_versions_are_replaced_never_misses_the_variable` | SQL Server: the same when the latest version isn't number 1 |
| `A_replacement_that_fails_changes_nothing` | SQLite: the insert is refused, and the earlier versions are still there |
| `WhileASecretIsReplaced_RunsAlwaysReadAValue`, `WhenReplacingASecretFails_ItIsNotLost` | The same for secrets, through `SecretVariableStore` |

The first three are in [VariableStoreContract](../../../Workflow.Tests/Persistence/VariableStoreContract.cs), which runs against SQLite, Postgres, SQL Server and NATS. The
last two are in [SecretVariableTests](../../../Workflow.Tests/Api/V1/SecretVariableTests.cs).
