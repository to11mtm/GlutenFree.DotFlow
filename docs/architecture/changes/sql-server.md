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
