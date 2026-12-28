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

## How fast it is

Whole runs are as fast as before in all stores, see [the comparison](sql-server.md#compared-with-the-other-stores). They save no variables and take no locks, so
those were measured by themselves (scenario `writes`). Postgres 15 in Docker, the median of three passes, `da3a458` against `24e51e8`:

| Calls per second | Before | Now |
| --- | ---: | ---: |
| Set 1 variable, one caller | 167 | 627 |
| Set 10 variables, one caller | 279 | 466 |
| Set 1 variable, 32 callers with a scope each | 2,192 | 15,682 |
| Set 1 variable, 32 callers, all the same one | 138 | 2,966 |
| Set 10 variables, 32 callers with a scope each | 5,701 | 9,377 |
| Set 10 variables, 32 callers, all the same ones | 263 | 1,794 |
| Replace a variable, one caller | 415 | 401 |
| Replace a variable, 32 callers | 8,224 | 7,681 |
| Take and release a lock, one caller | 736 | 725 |
| Take and release a lock, 32 callers | 13,265 | 12,322 |
| Ask for a lock that somebody has, one caller | 1,724 | 823 |
| Ask for a lock that somebody has, 32 callers | 12,405 | 13,857 |

- **Writers of the same variable gain most.** They no longer hold its lock over several round trips.
- For one caller, setting one variable gained more than the saved round trips explain. The rest was time spent waiting, neither in the database's execution nor in our
  processor time; we don't know what for.
- **Asking for a lock that somebody has takes 0.6 ms longer**, for the second command. Only the hourly clean-up and the setup of keys at the start use these locks.
- Replacing a variable, and taking a lock with 32 callers, are 7% slower.
- The locks with 32 callers have two passes of the old version, not three: one stopped with an error while taking and releasing locks. It didn't happen again in
  94,000 calls, and the message is lost.
- In SQLite, asking for a held lock takes 0.18 ms instead of 0.08 ms. The code for its variables is the same as before.
- SQL Server's change to linq2db (`19474b1` against `da3a458`) made no clear difference to any of these.

## Tests

| Test | What it would notice |
| --- | --- |
| `DistributedLockContract.Of_many_who_want_a_lease_that_has_ended_exactly_one_gets_it` | Two owners of one lock, or a token that doesn't go up by one |
| `PostgresSharedRegistrationTests.A_row_that_an_older_server_adds_at_the_same_time_is_changed_and_not_an_error` | An upsert that fails beside an older server |
| `PostgresRoundTripTests` | More commands than in the table above; variables that are saved only in part |
