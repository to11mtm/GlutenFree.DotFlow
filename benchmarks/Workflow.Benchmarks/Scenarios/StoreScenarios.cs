namespace Workflow.Benchmarks.Scenarios;

using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>Single calls to the stores, with many rows in them.</summary>
internal static class StoreScenarios
{
    // 20 workflows; the first has half of all runs.
    private const string WorkflowOf = "('00000000-0000-0000-0000-' || lpad((CASE WHEN i % 2 = 0 THEN 1 ELSE 1 + i % 20 END)::text, 12, '0'))::uuid";

    private static readonly Guid Busy = new("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Quiet = new("00000000-0000-0000-0000-000000000004");

    public static async Task DueAsync(Options options, Report report)
    {
        foreach (var kind in options.List("store", "postgres,sqlserver,sqlite"))
        {
            await using var store = await Store.OpenAsync(kind);
            var waits = store.Provider!.RunWaits!;
            var owners = store.Provider.ExecutionOwnership!;
            var have = 0;
            foreach (var parked in options.Numbers("parked", "100,10000,100000", "100"))
            {
                await SeedParkedAsync(store, have + 1, parked);
                have = parked;
                var calls = options.Number("calls", 50, 3);
                report.Add($"nothing due, {parked} parked, {kind}", await Measure.CallsAsync(5, calls, () => waits.FindDueAsync(DateTimeOffset.UtcNow, 200)));
                report.Add($"all due, {parked} parked, {kind}", await Measure.CallsAsync(2, calls, () => waits.FindDueAsync(DateTimeOffset.UtcNow.AddYears(5), 200)));
                report.Add($"orphan scan, {parked} parked, {kind}", await Measure.CallsAsync(5, calls, () => owners.ListAsync()));
            }
        }
    }

    /// <summary>Not about speed: is write-ahead logging accepted, and does it stay?</summary>
    public static async Task WalAsync(Options options, Report report)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotflow-bench-{Guid.NewGuid():N}.db");
        foreach (var (name, connectionString) in new[]
        {
            ("a file", $"Data Source={path}"),
            ("a named in-memory database, shared cache", $"Data Source=file:bench-{Guid.NewGuid():N};Mode=Memory;Cache=Shared"),
        })
        {
            foreach (var busy in new[] { false, true })
            {
                await using var other = new Microsoft.Data.Sqlite.SqliteConnection(connectionString);
                await other.OpenAsync();
                async Task<object?> Ask(Microsoft.Data.Sqlite.SqliteConnection connection, string sql)
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = sql;
                    command.CommandTimeout = 2;
                    return await command.ExecuteScalarAsync();
                }

                await Ask(other, "PRAGMA journal_mode=DELETE; CREATE TABLE IF NOT EXISTS t (x); ");
                if (busy)
                {
                    await Ask(other, "BEGIN IMMEDIATE; INSERT INTO t VALUES (1);");
                }

                string outcome;
                try
                {
                    await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(connectionString);
                    await connection.OpenAsync();
                    outcome = $"{await Ask(connection, "PRAGMA journal_mode=WAL;")}";
                    if (busy)
                    {
                        await Ask(other, "COMMIT;");
                    }

                    await using var later = new Microsoft.Data.Sqlite.SqliteConnection(connectionString);
                    await later.OpenAsync();
                    outcome += $", later connections: {await Ask(later, "PRAGMA journal_mode;")}, synchronous {await Ask(later, "PRAGMA synchronous;")}";
                }
                catch (Microsoft.Data.Sqlite.SqliteException ex)
                {
                    outcome = ex.Message;
                }

                report.Add($"{name}{(busy ? ", while somebody writes" : string.Empty)}", new Dictionary<string, object?> { ["outcome"] = outcome });
            }
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in new[] { path, path + "-wal", path + "-shm" })
        {
            File.Delete(file);
        }
    }

    public static async Task HistoryAsync(Options options, Report report)
    {
        await using var store = await Store.OpenAsync("postgres");
        var history = store.Provider!.ExecutionHistory;
        var notices = store.Provider.CompletionNotices!;
        var have = 0;
        foreach (var runs in options.Numbers("runs", "10000,500000", "1000"))
        {
            await SeedHistoryAsync(store, have + 1, runs);
            have = runs;
            var one = (Guid)(await store.QueryAsync($"SELECT id FROM executions WHERE workflow_id = '{Quiet}' LIMIT 1"))[0][0]!;
            var calls = options.Number("calls", 50, 3);

            async Task Time(string what, Func<Task> call) => report.Add($"{what}, {runs} runs", await Measure.CallsAsync(5, calls, call));

            await Time("list, busy workflow, page 1", () => history.FindExecutionsAsync(Busy, new ExecutionFilter(), new Pagination(1, 50)));
            await Time("list, busy workflow, page 1000", () => history.FindExecutionsAsync(Busy, new ExecutionFilter(), new Pagination(1000, 50)));
            await Time("list, quiet workflow, page 1", () => history.FindExecutionsAsync(Quiet, new ExecutionFilter(), new Pagination(1, 50)));
            await Time("list, busy workflow, failed only", () => history.FindExecutionsAsync(Busy, new ExecutionFilter(States: new[] { ExecutionState.Failed }), new Pagination(1, 50)));
            await Time("list, by correlation id", () => history.FindExecutionsAsync(null, new ExecutionFilter(CorrelationId: "order-100"), new Pagination(1, 50)));
            await Time("one run", () => history.GetExecutionAsync(one));
            await Time("node records of one run", () => history.GetNodeExecutionsAsync(one));
            await Time("never started (clean-up)", () => history.GetExecutionsInStateAsync(ExecutionState.Pending, DateTimeOffset.UtcNow, 200));
            await Time("left running (clean-up)", () => history.GetExecutionsInStateAsync(ExecutionState.Running, DateTimeOffset.UtcNow, 200));
            await Time("/status: notices waiting and given up", async () =>
            {
                await notices.ListAsync(CompletionNoticeState.Waiting, null, new Pagination(1, 1));
                await notices.ListAsync(CompletionNoticeState.GivenUp, null, new Pagination(1, 1));
            });
            await Time("notices due", () => notices.TakeDueAsync("shop", DateTimeOffset.UtcNow.AddYears(-20), TimeSpan.FromSeconds(60), 20));

            foreach (var (what, sql) in new[]
            {
                ("count, busy workflow", $"SELECT count(*) FROM executions WHERE workflow_id = '{Busy}'"),
                ("page 1, busy workflow", $"SELECT * FROM executions WHERE workflow_id = '{Busy}' ORDER BY started_at DESC LIMIT 50"),
                ("page 1, quiet workflow", $"SELECT * FROM executions WHERE workflow_id = '{Quiet}' ORDER BY started_at DESC LIMIT 50"),
            })
            {
                var plan = await store.QueryAsync($"EXPLAIN (ANALYZE, BUFFERS) {sql}");
                report.Add($"plan: {what}, {runs} runs", new Dictionary<string, object?> { ["plan"] = string.Join(" | ", plan.Select(l => ((string)l[0]!).Trim())) });
            }

            foreach (var size in await store.QueryAsync("SELECT relname::text, pg_total_relation_size(oid), pg_indexes_size(oid) FROM pg_class WHERE relkind = 'r' AND relname IN ('executions', 'execution_nodes', 'completion_notices') ORDER BY 1"))
            {
                report.Add($"size of {size[0]}, {runs} runs", new Dictionary<string, object?> { ["mb"] = (long)size[1]! / 1048576.0, ["ofWhichIndexesMb"] = (long)size[2]! / 1048576.0 });
            }
        }
    }

    /// <summary>Every run reads the global and the workflow's variables before its first node.</summary>
    public static async Task VariablesAsync(Options options, Report report)
    {
        foreach (var kind in options.List("store", "postgres,sqlserver,sqlite"))
        {
            foreach (var (names, versions) in new[] { (0, 0), (10, 1), (50, 1), (10, 1000) })
            {
                await using var store = await Store.OpenAsync(kind);
                var variables = store.Provider!.Variables;
                var scope = VariableScope.ForWorkflow(Busy);
                for (var i = 0; i < names; i++)
                {
                    await variables.SetVariableAsync(scope, $"v{i}", "value");
                }

                if (versions > 1)
                {
                    // Earlier versions, as "Save for future runs" adds one per run.
                    var id = store.IsPostgres ? $"'{Busy}'::uuid" : $"'{Busy}'";
                    var (series, now) = store.IsPostgres
                        ? ($"generate_series(2, {versions}) AS s(i)", "now()")
                        : store.IsSqlServer
                        ? ($"(SELECT TOP ({versions - 1}) 1 + ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS i FROM sys.all_columns) s", "SYSDATETIMEOFFSET()")
                        : ($"(WITH RECURSIVE c(i) AS (SELECT 2 UNION ALL SELECT i + 1 FROM c WHERE i < {versions}) SELECT i FROM c) s", "'2026-01-01T00:00:00.0000000+00:00'");
                    await store.ExecuteAsync($"INSERT INTO variables (scope_kind, scope_id, name, value, value_type, version, created_at, updated_at) SELECT 'Workflow', {id}, n.name, '\"value\"', 'System.String', s.i, {now}, {now} FROM {series}, (SELECT DISTINCT name FROM variables) n");
                }

                report.Add($"{names} variables, {versions} version(s), {kind}", await Measure.CallsAsync(10, options.Number("calls", 200, 3), () => variables.GetAllVariablesAsync(scope)));
            }
        }
    }

    /// <summary>Saving variables and taking locks. Runs of workflows that do nothing, as in matrix, do neither.</summary>
    public static async Task WritesAsync(Options options, Report report)
    {
        var seconds = options.Number("seconds", 2, 1);
        for (var pass = 1; pass <= options.Number("passes", 3, 1); pass++)
        {
            foreach (var kind in options.List("store", "postgres,sqlserver,sqlserver-snapshot,sqlite"))
            {
                await using var store = await Store.OpenAsync(kind);
                var variables = store.Provider!.Variables;
                var locks = store.Provider.Locks!;
                async Task CallAsync(string name, int atOnce, Func<int, Task> call)
                    => report.Add($"{name}, {atOnce} at once, {kind}, pass {pass}", await Measure.CallsAtOnceAsync(atOnce, TimeSpan.FromSeconds(seconds), call));

                foreach (var atOnce in options.Numbers("at-once", kind.StartsWith("sqlite", StringComparison.Ordinal) ? "1,4" : "1,32", "1,2"))
                {
                    foreach (var count in new[] { 1, 10 })
                    {
                        var values = Enumerable.Range(0, count).ToDictionary(i => $"v{i}", i => (object?)$"value {i}");
                        var own = Enumerable.Range(0, atOnce).Select(_ => VariableScope.ForWorkflow(Guid.NewGuid())).ToArray();
                        await CallAsync($"set {count}, own scope", atOnce, i => variables.SetVariablesAsync(own[i], values));
                        if (atOnce > 1)
                        {
                            await CallAsync($"set {count}, same scope", atOnce, _ => variables.SetVariablesAsync(own[0], values));
                        }
                    }

                    var scopes = Enumerable.Range(0, atOnce).Select(_ => VariableScope.ForWorkflow(Guid.NewGuid())).ToArray();
                    await CallAsync("replace", atOnce, i => variables.ReplaceVariableAsync(scopes[i], "secret", "value"));

                    var names = Enumerable.Range(0, atOnce).Select(_ => $"lock-{Guid.NewGuid():N}").ToArray();
                    await CallAsync("take and release a lock", atOnce, async i => await (await locks.TryAcquireAsync(names[i], TimeSpan.FromMinutes(1)))!.ReleaseAsync());

                    var held = $"held-{Guid.NewGuid():N}";
                    await locks.TryAcquireAsync(held, TimeSpan.FromHours(1));
                    await CallAsync("ask for a held lock", atOnce, _ => locks.TryAcquireAsync(held, TimeSpan.FromMinutes(1)));
                }
            }
        }
    }

    private static Task SeedParkedAsync(Store store, int from, int to)
    {
        // Checkpoints of 4 KB: a small workflow with small values.
        if (store.IsPostgres)
        {
            return store.ExecuteAsync($"""
                INSERT INTO executions (id, workflow_id, state, started_at) SELECT md5('p' || i)::uuid, '{Busy}', 'Waiting', now() FROM generate_series({from}, {to}) i;
                INSERT INTO execution_ownership (execution_id, workflow_id, owner, resumable, sequence, checkpoint)
                  SELECT md5('p' || i)::uuid, '{Busy}', '{IRunWaitStore.ParkedOwner}', false, 1, decode(repeat(md5(i::text), 256), 'hex') FROM generate_series({from}, {to}) i;
                INSERT INTO run_waits (execution_id, node_id, open, since, deadline) SELECT md5('p' || i)::uuid, 'wait', true, now(), now() + interval '1 year' + i * interval '1 second' FROM generate_series({from}, {to}) i;
                ANALYZE executions, execution_ownership, run_waits;
                """);
        }

        if (store.IsSqlServer)
        {
            // GENERATE_SERIES is only there since 2022.
            var numbers = $"(SELECT TOP ({to - from + 1}) {from - 1} + ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS i FROM sys.all_columns a CROSS JOIN sys.all_columns b) s";
            const string Uuid = "CAST(HASHBYTES('MD5', CONCAT('p', i)) AS UNIQUEIDENTIFIER)";
            return store.ExecuteAsync($"""
                INSERT INTO executions (id, workflow_id, state, started_at) SELECT {Uuid}, '{Busy}', 'Waiting', SYSDATETIMEOFFSET() FROM {numbers};
                INSERT INTO execution_ownership (execution_id, workflow_id, owner, resumable, sequence, [checkpoint])
                  SELECT {Uuid}, '{Busy}', '{IRunWaitStore.ParkedOwner}', 0, 1, CAST(REPLICATE(CAST(HASHBYTES('SHA2_512', CONCAT('c', i)) AS VARCHAR(64)), 64) AS VARBINARY(4096)) FROM {numbers};
                INSERT INTO run_waits (execution_id, node_id, [open], since, deadline) SELECT {Uuid}, 'wait', 1, SYSDATETIMEOFFSET(), DATEADD(second, i, DATEADD(year, 1, SYSDATETIMEOFFSET())) FROM {numbers};
                UPDATE STATISTICS executions; UPDATE STATISTICS execution_ownership; UPDATE STATISTICS run_waits;
                """);
        }

        // SQLite has its ids as text, in the form that .NET writes.
        const string Id = "printf('00000000-0000-0000-0000-%012d', i)";
        var series = $"WITH RECURSIVE s(i) AS (SELECT {from} UNION ALL SELECT i + 1 FROM s WHERE i < {to})";
        return store.ExecuteAsync($"""
            BEGIN;
            {series} INSERT INTO executions (id, workflow_id, state, started_at) SELECT {Id}, '{Busy}', 'Waiting', '2026-01-01T00:00:00.0000000+00:00' FROM s;
            {series} INSERT INTO execution_ownership (execution_id, workflow_id, owner, resumable, sequence, checkpoint) SELECT {Id}, '{Busy}', '{IRunWaitStore.ParkedOwner}', 0, 1, randomblob(4096) FROM s;
            {series} INSERT INTO run_waits (execution_id, node_id, open, since, deadline) SELECT {Id}, 'wait', 1, '2026-01-01T00:00:00.0000000+00:00', strftime('%Y-%m-%dT%H:%M:%S.0000000+00:00', 'now', '+1 year', i || ' seconds') FROM s;
            COMMIT;
            """);
    }

    // Three nodes a run, about 300 bytes of values each; one run in 100 has a correlation id, shared by ten runs; one in ten a notice.
    private static Task SeedHistoryAsync(Store store, int from, int to) => store.ExecuteAsync($"""
        INSERT INTO executions (id, workflow_id, state, started_at, completed_at, inputs, outputs, triggered_by, workflow_revision, correlation_id)
          SELECT md5(i::text)::uuid, {WorkflowOf}, CASE WHEN i % 50 = 0 THEN 'Failed' ELSE 'Completed' END,
            now() - interval '1 year' + i * interval '1 minute', now() - interval '1 year' + i * interval '1 minute',
            jsonb_build_object('order', i, 'note', repeat('x', 100)), jsonb_build_object('after.output', repeat('y', 200)), 'bench', 1,
            CASE WHEN i % 100 = 0 THEN 'order-' || (i / 1000 * 100) END
          FROM generate_series({from}, {to}) i;
        INSERT INTO execution_nodes (execution_id, node_id, state, started_at, completed_at, inputs, outputs, duration_ms)
          SELECT md5(i::text)::uuid, 'n' || n, 'Completed', now() - interval '1 year' + i * interval '1 minute', now() - interval '1 year' + i * interval '1 minute',
            jsonb_build_object('input', repeat('x', 100)), jsonb_build_object('output', repeat('y', 200)), 3
          FROM generate_series({from}, {to}) i, generate_series(1, 3) n;
        INSERT INTO completion_notices (id, execution_id, endpoint, payload, state, created_at, since, attempts, next_attempt_at, delivered_at)
          SELECT md5(i::text)::uuid, md5(i::text)::uuid, 'shop', repeat('p', 200), 'Delivered', now(), now(), 1, now(), now() FROM generate_series({from}, {to}) i WHERE i % 10 = 0;
        ANALYZE executions, execution_nodes, completion_notices;
        """);
}
