# The last raw SQL in the Postgres and SQLite stores

The SQL that had stayed in the stores is made by linq2db now, as in SQL Server. What the stores do and the tables are unchanged. **There is no migration**, and
servers of the version before can run beside new ones during a rolling update.

## What replaced it

| What was SQL | Now |
| --- | --- |
| Taking a lock (both): an upsert with a condition | Two statements, see below |
| Webhooks, connections and tables in Postgres: `ON CONFLICT` on an index on `lower(...)` | The index decides, see below |
| Advisory locks for variables and migrations in Postgres | Functions in `PostgresFunctions` |
| Health checks: `SELECT 1` | A query for the database's clock |
| `PRAGMA journal_mode` in the SQLite migration runner | Stays. It is a setting, not a query |

## Taking a lock

```mermaid
flowchart LR
    A["Update the row,<br/>if its lease has ended"] -->|"one row"| Mine["Taken:<br/>the token is one higher"]
    A -->|"no row"| B["Insert a row,<br/>unless there is one"]
    B -->|"inserted"| First["Taken: token 1"]
    B -->|"there is one"| No["Somebody has it"]
```

Each statement decides by itself, and only one of many callers can succeed with it. Rows of locks are never deleted. So Postgres needs no transaction around the two.
SQLite has one, as before, because of [how it returns rows](linq2db-stores.md#for-whoever-writes-the-next-store).

## Ids that ignore case, in Postgres

```mermaid
flowchart LR
    U["Update by lower(id)"] -->|"one row"| Done
    U -->|"no row"| I["Insert"]
    I -->|"inserted"| Done
    I -->|"the unique index refuses:<br/>somebody was faster"| U
```

A webhook that is registered isn't changed if the id is taken: that is a conflict, whether the row was there before or came in between.

Two other ways were considered:

- **A generated column with the id in lower case as the key.** linq2db can use it, with the `keySelector` of `InsertOrUpdateAsync`. But older servers need the
  index on `lower(...)` for their `ON CONFLICT`, and with two unique indexes, upserts at the same time can fail with a duplicate key.
- **An advisory lock before the update.** Older servers don't take it, so the index would have to decide anyway.

## Variables in Postgres

The lock of each name and the insert go to the server together, as one batch, which is a transaction of its own. The insert finds the next version of each name itself.

| Commands | Before | Now |
| --- | ---: | ---: |
| Set one variable | 2, and a commit | 1 |
| Set several variables | 3, and a commit | 1 |
| Replace a variable | 3, and a commit | 3, and a commit |

The locks have the same names as before, so older and newer servers wait for each other.

The speed before and after is being measured.

## Tests

| Test | What it would notice |
| --- | --- |
| `DistributedLockContract.Of_many_who_want_a_lease_that_has_ended_exactly_one_gets_it` | Two owners of one lock, or a token that doesn't go up by one |
| `PostgresSharedRegistrationTests.A_row_that_an_older_server_adds_at_the_same_time_is_changed_and_not_an_error` | An upsert that fails beside an older server |
| `PostgresRoundTripTests` | More commands than in the table above; variables that are saved only in part |
