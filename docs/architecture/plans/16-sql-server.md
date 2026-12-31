# Plan 16: SQL Server

**Status:** built, 2026-12-27, except Entra sign-in. How to use it: [SQL Server](../changes/sql-server.md). What is marked *probed* was run against a
real server with linq2db 6.3.0 and Microsoft.Data.SqlClient 7.1.2.

## Goal

DotFlow can keep everything in a SQL Server database, alone or with several servers in a cluster, with the same guarantees as Postgres:
`Persistence:Provider = sqlserver`. All stores are offered, and the same contract tests pass against a real server.

## Decisions (owner, 2026-12-27)

| # | Question | Decision |
| --- | --- | --- |
| 1 | Does it include the database modules (item 2.4.a.P3)? | Yes, after the provider |
| 2 | Which versions? | 2019 to 2025 and Azure SQL. The version can be chosen; by default the server is asked |
| 3 | The native `json` type, where the server has it? | Only for lists that can't be harmed: tags, webhook methods, table columns. *Probed*: the type stores `1.5e-12` as `0`, refuses numbers above 1e38, keeps the first of two equal keys, and takes only objects and arrays. Definitions, values and variables are always text |
| 4 | Who turns on `READ_COMMITTED_SNAPSHOT`? | The administrator. DotFlow only warns |

### Decision 4: readers and writers

In Postgres a read never waits for a write. In SQL Server it does, unless the database has `READ_COMMITTED_SNAPSHOT` on. Azure SQL has it by
default, a server of one's own doesn't. Without it everything stays correct, but the run list waits while a workflow is purged.

It is a setting of the whole database, so it also changes how other applications in it read. Turning it on needs `ALTER` permission and no
other connection, not even an idle one: *probed*, it otherwise waits without end, or gives up after 20 s with `NO_WAIT`.

## How each point is solved

| Point | Postgres | SQL Server |
| --- | --- | --- |
| Insert if absent, upsert, upsert with a condition | `ON CONFLICT` | linq2db `Merge("HOLDLOCK")` with the values as parameters. *Probed*: one winner in every race. linq2db's `InsertOrUpdateAsync` is a `MERGE` **without** the hint: duplicate-key errors in the same test. No SQL text is needed, also not for the distributed lock (`MergeWithOutputAsync`). **The key has to be the clustered one:** otherwise the server scans a small table, `HOLDLOCK` then locks all of it, and calls about other keys deadlock (found by a test with blobs) |
| Taking due notices | `FOR UPDATE SKIP LOCKED` | `ROWLOCK, UPDLOCK, READPAST` on a `TOP` query that is updated with `OUTPUT`. *Probed*: 8 takers, 200 rows, none twice, never more than the limit |
| Locking a run | `FOR UPDATE` | `ROWLOCK, UPDLOCK`. Same order: the run first |
| Writers of variables take turns | advisory lock for each variable | `sp_getapplock` for the transaction, called through linq2db. One lock for each scope, so one call for any number of variables, and no order to keep. Its result has to be checked |
| Several servers migrate at once | advisory lock | `sp_getapplock` for the session, on a connection without pooling |
| Tags | `text[]`, `@>` | A JSON array, compared with `OPENJSON` in the query. *Probed*: whole tags, also with commas, quotes and emoji |
| Upper and lower case | `lower(...)` index | A key column with the id in lower case, made by .NET, as primary key. The id as written is kept beside it |
| Request key | partial unique index | The same: a filtered index |
| The database's clock | `clock_timestamp()` | `SYSUTCDATETIME()`. It is read when a statement starts, so a statement that had to wait sees an older time: a lease can look valid for longer, never expired too early |
| Times | `timestamptz` | `datetimeoffset(7)`, always UTC. It keeps all digits of .NET |
| Node record queue | `PostgresException`, not transient; `BulkCopy` | `SqlException` of class 11 to 16 that isn't a timeout, deadlock or lock timeout. The records are one JSON parameter (`JsonTable`, which makes the SQL from the linq2db mapping): with a parameter for each value, every number of records is another statement to compile. *Measured* with 100 records: 4 ms, against 26 ms with `BulkCopyType.MultipleRows` and 11 ms with `SqlBulkCopy`. 4 writers; 8 are no better |
| Order of `execution_nodes` | by number, and an index on the run | By run, then number. By number, all writers wait for the last page: whole runs were a third slower, and node records were saved 20 times later |
| Shared reads (`ReadQueue`) | `ReadQueue` alone | With `NOWAIT`, `FORCESEEK` and the ids as one parameter: [why](../changes/sql-server.md#reading-together) |
| Deadlock victim (1205) | rare | The same lock order. The server has undone everything then, so the store runs the whole transaction again, at most 3 times |

### Text columns

- **Every text column has the collation `Latin1_General_100_BIN2`**, whatever the database's own is. The default ignores case, so `x` and `X`
  would be one variable. It also takes any emoji for any other (*probed*).
- **SQL Server ignores spaces at the end when it compares**, in every collation. `"a"` and `"a "` would be one variable or blob.
  Names that end in a space are therefore refused when written, instead of being mixed up. This is the one difference to Postgres.
- **Keys have a limit** (900 bytes for the clustered one, 1,700 for others), so ids get a length. *Probed*: a longer value is refused (error 2628) and not cut,
  also in `BulkCopy` with parameters.
- Each column's type and length is in the mapping.

### Large values

*Probed*: the driver reads binary data fast (5 MB in 50 ms), but long texts slowly when it reads with `async`: 6 MB in 0.3 s, against 0.03 s
without. It has switches that fix this for the whole process; they are described and not set.

## Steps

1. **Project, tables, migration runner.** One first migration with today's whole schema: there are no old databases to upgrade.
2. **Stores**, each with its contract against a real server.
3. **Wiring:** `BuildPersistenceProvider`, `CreateProvider` (composite), connections and table catalog, the startup warning. The checks that
   ask for the Postgres classes by name become a property both have.
4. **Tests that aren't contracts:** round trips, servers that start together, shared webhooks and connections with two API hosts, long values.
5. **Docs:** the persistence page, configuration, memorizer.
6. The database modules, as a piece of its own.

## Not planned

Memory-optimised tables, moving data from Postgres or SQLite to SQL Server, Entra sign-in out of the box (with this driver it needs an extra
package, `Microsoft.Data.SqlClient.Extensions.Azure`).
