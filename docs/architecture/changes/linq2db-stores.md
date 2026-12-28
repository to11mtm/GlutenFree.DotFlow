# The SQL stores use linq2db

Some stores in `Workflow.Persistence.Sqlite` and `Workflow.Persistence.Postgres` were written with SQL text and ADO.NET, although
the project's data access library is linq2db. They now work like their neighbours. What they do, the tables and the stored formats
haven't changed, and there is no migration.

Four statements stayed SQL then. They have been replaced since, see [the last raw SQL](linq2db-postgres-sqlite.md).

## How a store works

```mermaid
flowchart LR
    Store["Store, e.g. RunWaitStore"] -->|Create| Factory[WorkflowDataConnectionFactory]
    Factory --> Db["WorkflowDataConnection, one per call"]
    Db -->|"tables, e.g. RunWaits"| Entities["Entity classes in Data/Entities"]
    Db -->|"BeginTransactionAsync, if there are several statements"| Tx[Transaction]
    Entities --> Query["LINQ: Where, Set, UpdateAsync"]
    Functions["SqliteFunctions, PostgresFunctions: database clock, lower, advisory locks"] --> Query
    Query --> Database[(Database)]
    Tx --> Database
    Query -->|"ToSqlQuery, several at once"| Batch["StatementBatch (Postgres)"] --> Database
```

A conditional write is one statement, and its affected-row count is the answer. If it takes more than one, the store holds the
lock of the run's row in `executions` (Postgres) or of the database (SQLite) meanwhile.

## The stores

| Store | How it uses linq2db |
| --- | --- |
| `ExecutionOwnershipStore` (both) | LINQ; `InsertOrUpdateAsync` without an update to create a row only once |
| `RunWaitStore` (both) | LINQ in a transaction that locks the run first. The upsert with a condition is an update, then an insert if there is no row; both under the lock |
| `DistributedLock` (both) | LINQ with the database's clock. To acquire: an update of a lease that has ended, then `InsertOrUpdateAsync` without an update for a new name |
| `SqliteWorkflowTableCatalog` | LINQ, `InsertOrUpdateAsync` |
| `PostgresWorkflowTableCatalog` | LINQ; `UniqueIndex` for the upsert, because linq2db can't name an index on `lower(...)` as the conflict |
| `PostgresWebhookRegistrationRepository` | LINQ; `UniqueIndex` for the insert |
| `PostgresDbConnectionRegistry` | LINQ; `UniqueIndex` for the upsert |
| `PostgresVariableStore` | LINQ; `StatementBatch` sends the locks of the names and the insert together |

The migration lock and the health checks use linq2db too. `PRAGMA journal_mode` in the SQLite runner is a setting and stays.

## For whoever writes the next store

| Topic | What to know |
| --- | --- |
| Insert only if absent | `InsertOrUpdateAsync(insert, null)` is `ON CONFLICT (primary key) DO NOTHING`; it returns 1 or 0. The entity needs `[PrimaryKey]` |
| Insert only if there is no such row | Take the values from a list: `new[] { id }.AsQueryable(db, ids => ids.Parameterize()).Where(id => !table.Any(…)).Into(table)`. **From `db.SelectQuery(() => …)`, linq2db drops the `Where` without an error** and always inserts |
| Postgres: an index on an expression decides | `UniqueIndex`: update, insert if there was no row, and update again if the index refuses the insert. Not in a transaction, which would be lost with the refusal |
| Postgres: several statements in one round trip | `db.ExecuteTogetherAsync(statements)` with `ToSqlQuery()` of each. All or none. linq2db has no `ToSqlQuery()` for deletes |
| Postgres: a lock without a row | `PostgresFunctions.LockUntilCommit`. It has to be a statement of its own before those that rely on it, not a part of them: a statement sees what was committed when it began, before it waited |
| Upsert | `InsertOrUpdateAsync(insert, update)` is one statement, but takes no condition. `InsertOrReplaceAsync` doesn't write the key columns, so a changed casing would be lost |
| `Merge` | Not supported for SQLite. On Postgres, two at once can fail with a duplicate key, which `ON CONFLICT` doesn't |
| SQLite transactions | `BeginTransactionAsync()` takes the write lock at once (`BEGIN IMMEDIATE`). With `IsolationLevel.ReadUncommitted` it doesn't |
| Postgres row lock | `.AsPostgreSQL().ForUpdateHint()` before `FirstOrDefaultAsync` gives `LIMIT 1 FOR UPDATE` |
| Text times in SQLite | `string.Compare(column, value, StringComparison.Ordinal) <= 0` also matches rows where a nullable column is `NULL`. Add `column != null` |
| Case-insensitive ids in Postgres | `ToLower()` and `Sql.Lower` on a value are computed in .NET, which disagrees with Postgres about some letters. Use `PostgresFunctions.EqualIgnoringCase` |
| SQL Server: any upsert or insert if absent | `.Merge(MergeHint.OneAtATime)` with `.Using(db.SelectQuery(() => …))`. `InsertOrUpdateAsync` has no `HOLDLOCK` there, so two at once can fail with a duplicate key. The key has to be the clustered one, or `HOLDLOCK` locks the whole table |
| SQL Server: insert many rows | `db.ExecutionNodes.InsertAllAsync(rows)` (`JsonTable`): one parameter and always the same statement. `BulkCopy` with parameters is another statement for each number of rows |
| SQL Server row lock | `.AsSqlServer().WithRowLock().WithUpdLock()` on the table; with `.WithReadPast()` it skips rows that somebody else has |
| SQL Server: several ids or names | `SqlServerFunctions.IsOneOf(column, json)`, LINQ over `SqlFn.OpenJson`. `Contains` writes the ids into the statement, which is compiled anew each time |
| `UPDATE … RETURNING` | `UpdateWithOutputAsync((_, row) => row)` on the `.Set(…)`s. The rows come in no particular order. In SQLite, in a transaction |
| Take rows that nobody else is taking (Postgres) | `.AsPostgreSQL().ForUpdateSkipLockedHint()` with a limit goes into `.AsCte()`: Postgres may run a plain subquery more than once, and take more than the limit |
| `BulkCopy` with parameters | **Cuts off texts after 255 characters in SQLite, without an error,** if the mapping doesn't say that they are longer. `WorkflowDataConnectionFactory` says it for all texts. A new factory or a connection without it needs `DataType.Text` |
| Joins on a column that can be `NULL` | linq2db adds `OR … IS NULL`, and Postgres can't use the index for it. If the rows in question all have a value, say so with `PostgresFunctions.NotNull`. `Sql.ToNotNull` doesn't help here |
| `list.Contains(column)` | The values are part of the SQL, so linq2db makes the query anew for each new list. That costs more than a small query itself: use `==` for one value |
| The database's clock | `SqliteFunctions` and `PostgresFunctions`; mark new ones `ServerSideOnly` |
| `RETURNING` in SQLite | Only in a transaction with an explicit commit, or contention fails with "database is locked" |
