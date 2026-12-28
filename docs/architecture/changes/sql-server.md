# SQL Server

DotFlow can keep all its data in SQL Server, on one server or in a cluster, with the same guarantees as in Postgres. The database modules and
Linq Studio can work with SQL Server too. The design and its reasons are in [plan 16](../plans/16-sql-server.md).

## Setting it up

```jsonc
"Persistence": {
  "Provider": "sqlserver",
  "ConnectionString": "Server=db;Database=dotflow;User Id=dotflow;Password=…",
  "ServerVersion": "auto"   // or 2019, 2022, 2025
}
```

1. Create the database. DotFlow creates the tables at its first start, and needs the right to do that (`db_ddladmin`) besides reading and writing.
2. **Turn on `READ_COMMITTED_SNAPSHOT`** while nothing else uses the database. Azure SQL has it on already.

   ```sql
   ALTER DATABASE dotflow SET READ_COMMITTED_SNAPSHOT ON;
   ```

   Without it everything is correct, but reading waits for writing, for example the list of runs while a workflow is purged. DotFlow warns about
   it at each start and doesn't change it, because it applies to the whole database, also to other applications in it.
3. A server with a certificate of its own making needs `TrustServerCertificate=true`. That is for development only.

| `ServerVersion` | What it does |
| --- | --- |
| `auto` (default) | Asks the server. This is also right for Azure SQL |
| `2019`, `2022` | Uses the SQL of that version. Lists are stored as text |
| `2025` | The same, and new tables use the `json` type for lists. The server doesn't start if it has no such type |

In a composite, each part has its own `ServerVersion` beside its `ConnectionString`.

Signing in with Microsoft Entra isn't built in: the driver needs the package `Microsoft.Data.SqlClient.Extensions.Azure` for it.

## What is different from Postgres

| Topic | In SQL Server |
| --- | --- |
| Names that end in a space | Refused for variables, blobs, webhooks, connections, tables and nodes that wait. SQL Server ignores such spaces when it compares, so `"a "` would overwrite `"a"` |
| Long names | Keys have a limit, and a longer one is refused, not cut: blob keys, webhook ids and lock names 450 characters, variables 500, node ids 440, connection and table names 225 |
| JSON | Text, except tags, webhook methods and the columns of a table definition. The server's `json` type stores `1.5e-12` as `0` and refuses numbers above 1e38, so it is only used where there are no numbers from users (decided 2026-12-27) |
| Deadlocks | The server can end any statement to resolve one, and undoes it. `WorkflowDataConnectionFactory.RunAsync` runs the call again, up to 3 times |
| Very long texts | Reading several megabytes of text is slow: 0.3 s for 6 MB. Setting the driver's switches `Switch.Microsoft.Data.SqlClient.UseCompatibilityProcessSni` and `…UseCompatibilityAsyncBehaviour` to `false` in `runtimeconfig.json` makes it 0.03 s. They apply to the whole process, so DotFlow leaves them |

## Reading together

Runs that start at the same time read their workflows and variables with shared queries, and so do live views that look at runs, as in Postgres (`ReadQueue`). In SQL Server that needs
three more rules, which are in `SharedReads`. They hold with `READ_COMMITTED_SNAPSHOT` on and off, so the stores don't ask which it is.

| Rule | Why |
| --- | --- |
| A shared query never waits for a lock (`NOWAIT`). If it meets one, its keys are read one by one, outside the queue | With the setting off, each locked row would stop one of the few readers. With 12 of 2,000 workflows locked, a plain queue completed no read at all |
| Rows are looked up, never searched for (`FORCESEEK`) | SQL Server 2019 scans a small table even for one id, and then waits for rows nobody asked for |
| The ids are one parameter, a JSON array | Written into the statement, as `Contains` does, each combination is compiled anew. The queue was slower than none that way |

8 readers with up to 10 keys each were the best or close to it in all cases. Measured with the stores, on a laptop with 2022:

| Workflows read per second | One by one | Shared |
| --- | ---: | ---: |
| 128 callers | 18,000 | 44,000 |
| 1 caller | 1,300 | 1,200 |

The numbers are the same with the setting on and off.

## Compared with the other stores

Whole runs of 10 nodes that do nothing, on one laptop with the databases in Docker (Ryzen 9 7945HX, 2026-12-28, commit `24e51e8`). The median of three passes. Everything is in
[benchmarks/results/2026-12-28-linq2db](../../../benchmarks/results/2026-12-28-linq2db), and [how it is measured](../../../benchmarks/README.md#compare-the-stores).

| Runs per second | 1 at once | 32 at once | 128 at once |
| --- | ---: | ---: | ---: |
| No store | 3,552 | 18,421 | 19,451 |
| Postgres 15 | 173 | 2,287 | 3,764 |
| SQL Server 2022 | 122 | 1,210 | 1,567 |
| SQL Server 2022, `READ_COMMITTED_SNAPSHOT` | 119 | 1,230 | 1,588 |
| SQL Server 2025, `READ_COMMITTED_SNAPSHOT` (the day before, `19474b1`) | 118 | 1,092 | 1,527 |
| SQLite | 19 | 26 | |

| Until the end of a run is saved, p50 in ms | 1 at once | 32 at once | 128 at once |
| --- | ---: | ---: | ---: |
| Postgres 15 | 10.0 | 23.0 | 63.6 |
| SQL Server 2022 | 15.9 | 51.1 | 123.4 |
| SQL Server 2022, `READ_COMMITTED_SNAPSHOT` | 16.1 | 49.8 | 117.4 |
| SQL Server 2025, `READ_COMMITTED_SNAPSHOT` (the day before, `19474b1`) | 16.7 | 51.7 | 138.8 |
| SQLite | 615 | 1,269 | |

- **The version and the setting make no difference here.** Nothing in these runs reads what others are writing for long. The setting is for lists and purges beside them.
- **SQL Server waits for the disk** at each commit. In Docker on a laptop that says little about a real server.
- 100 nodes side by side: 372 runs per second against 657 of Postgres, with 32 at once. 400 different workflows instead of one: 1,218 against 2,052.
- **That linq2db makes the SQL costs nothing here.** Against [the day before](../../../benchmarks/results/2026-12-27-stores), when SQL Server still had its own SQL text (`19474b1`),
  all differences are within the spread. These runs save no variables and take no locks; those are [measured by themselves](linq2db-postgres-sqlite.md#how-fast-it-is).

This comparison also found two mistakes in the first version of the SQL Server stores, which are fixed: each number of node records was another statement to compile, and
all writers added to the same page of the table. Together they halved the speed with 128 runs at once.

## Database modules

The provider keys are `sqlserver` (asks for the version), `sqlserver-2019`, `sqlserver-2022` and `sqlserver-2025`. See
[database modules](../../database-modules.md#provider-notes). Found on the way: typed linq didn't find tables with a schema, in Postgres either, and every
imported table has one. A node that was compiled before has to be saved again.

## Tests

Every SQL contract runs twice: on 2022 with all JSON as text and `READ_COMMITTED_SNAPSHOT` off, and on 2025 with `json` and the setting on. The first can
be another version:

```powershell
$env:DOTFLOW_SQLSERVER_IMAGE = "mcr.microsoft.com/mssql/server:2019-latest"; dotnet test Workflow.Tests.Integration --filter "FullyQualifiedName~SqlServer"
```

Azure SQL itself wasn't tested.
