# Plan 16: SQL Server

**Status:** draft, 2026-12-27. Four decisions are open (below). Built on `feature/sql-perf-boost` @ `20be6a8`. What is marked *probed* was
run against SQL Server 2022 with linq2db 6.3.0 and Microsoft.Data.SqlClient 7.1.2.

## Goal

DotFlow can keep everything in a SQL Server database, alone or with several servers in a cluster, with the same guarantees as Postgres:
`Persistence:Provider = sqlserver`. All stores are offered, and the same contract tests pass against a real server.

## Decisions to make

| # | Question | Proposal | Why |
| --- | --- | --- | --- |
| 1 | Does "SQL Server support" include the **database modules** (a workflow that queries a SQL Server)? | Decide; it is separate work after the provider | Item 2.4.a.P3. The driver is there then, but the modules have their own dialect questions: parameters, new ids, bulk insert, catalog import, Linq Studio |
| 2 | JSON columns: `nvarchar(max)`, or the native `json` type? | `nvarchar(max)` | `json` needs SQL Server 2025 or Azure SQL. No query of ours looks inside, except the tag filter |
| 3 | Oldest supported server? | 2019 (and Azure SQL) | 2016 is out of support, 2017 until October 2027. Tests run on 2022, whose image is here |
| 4 | Who turns on `READ_COMMITTED_SNAPSHOT`? | The provider, when it creates its tables in a database; if it may not, or on an existing one, it warns and goes on | See below |

### Decision 4: readers and writers

In Postgres a read never waits for a write. In SQL Server it does, unless the database has `READ_COMMITTED_SNAPSHOT` on. Azure SQL has it by
default, a server of one's own doesn't. Without it everything stays correct, but the run list waits while a workflow is purged.

It is a setting of the whole database, so it also changes how other applications in it read. Turning it on needs `ALTER` permission and no
other connection, not even an idle one: *probed*, it otherwise waits without end, or gives up after 20 s with `NO_WAIT`. So the only good
moment is the first start.

## How each point is solved

| Point | Postgres | SQL Server |
| --- | --- | --- |
| Insert if absent, upsert, upsert with a condition | `ON CONFLICT` | linq2db `Merge("HOLDLOCK")` with the values as parameters. *Probed*: one winner in every race. linq2db's `InsertOrUpdateAsync` is a `MERGE` **without** the hint: duplicate-key errors in the same test. No SQL text is needed, also not for the distributed lock (`MergeWithOutputAsync`) |
| Taking due notices | `FOR UPDATE SKIP LOCKED` | `ROWLOCK, UPDLOCK, READPAST` on a `TOP` query that is updated with `OUTPUT`. *Probed*: 8 takers, 200 rows, none twice, never more than the limit |
| Locking a run | `FOR UPDATE` | `ROWLOCK, UPDLOCK`. Same order: the run first |
| Writers of one variable take turns | advisory lock | `sp_getapplock` for the transaction, in the order of the names. Its result has to be checked, and names are hashed because it cuts them at 255 characters. SQL text, because it is a procedure |
| Several servers migrate at once | advisory lock | `sp_getapplock` for the session, on a connection without pooling |
| Tags | `text[]`, `@>` | A JSON array in `nvarchar(max)`, compared with `OPENJSON` in the query. *Probed*: whole tags, also with commas, quotes and emoji |
| Upper and lower case | `lower(...)` index | A key column with the id in lower case, made by .NET, as primary key. The id as written is kept beside it |
| Request key | partial unique index | The same: a filtered index |
| The database's clock | `clock_timestamp()` | `SYSUTCDATETIME()`. It is read when a statement starts, so a statement that had to wait sees an older time: a lease can look valid for longer, never expired too early |
| Times | `timestamptz` | `datetimeoffset(7)`, always UTC. It keeps all digits of .NET |
| Node record queue | `PostgresException`, not transient | `SqlException` of class 11 to 16 that isn't a timeout, deadlock or lock timeout. `BulkCopyType.MultipleRows`; *probed*, `SqlBulkCopy` is slower for 100 rows (30 ms against 18) |
| Deadlock victim (1205) | rare | The same lock order. The server has undone everything then, so the store runs the whole transaction again, at most 3 times |

### Text columns

- **Every text column has the collation `Latin1_General_100_BIN2`**, whatever the database's own is. The default ignores case, so `x` and `X`
  would be one variable. It also takes any emoji for any other (*probed*).
- **SQL Server ignores spaces at the end when it compares**, in every collation. `"a"` and `"a "` would be one variable or blob.
  Names that end in a space are therefore refused when written, instead of being mixed up. This is the one difference to Postgres.
- **Keys have a limit** (1,700 bytes per index), so ids get a length. *Probed*: a longer value is refused (error 2628) and not cut,
  also in `BulkCopy` with parameters.
- Each column's type and length is in the mapping.

### Large values

*Probed*: reading 8 MB with `async` takes 0.8 s, without it 0.1 s, a known weakness of the driver. Checkpoints and blobs of that size are rare.
To be measured again in the finished stores, with the driver's switches for it.

## Steps

1. **Project, tables, migration runner.** One first migration with today's whole schema: there are no old databases to upgrade.
2. **Stores**, each with its contract against a real server.
3. **Wiring:** `BuildPersistenceProvider`, `CreateProvider` (composite), connections and table catalog, the startup warning. The checks that
   ask for the Postgres classes by name become a property both have.
4. **Tests that aren't contracts:** round trips, servers that start together, shared webhooks and connections with two API hosts, long values.
5. **Docs:** the persistence page, configuration, memorizer.
6. If decision 1 is yes: the database modules, as a piece of its own.

## Not planned

Memory-optimised tables, moving data from Postgres or SQLite to SQL Server, Entra sign-in out of the box (with this driver it needs an extra
package, `Microsoft.Data.SqlClient.Extensions.Azure`).
