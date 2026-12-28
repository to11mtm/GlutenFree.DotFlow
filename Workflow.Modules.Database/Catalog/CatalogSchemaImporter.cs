// <copyright file="CatalogSchemaImporter.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Database.Catalog;

using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Data;
using Workflow.Modules.Database.Abstractions;

/// <summary>
/// 📥 One-shot schema import — introspects a live connection and populates <see cref="IWorkflowTableCatalog"/>
/// (Q17/D19, 2.4.b.4)~ ✨. No Roslyn dependency, so it lives in the shared Database project.
/// </summary>
public interface ICatalogSchemaImporter
{
    /// <summary>
    /// Introspects the named connection's schema and upserts its tables into the catalog~ 🎯.
    /// </summary>
    /// <param name="connectionId">The named connection id.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of tables imported.</returns>
    /// <exception cref="ConnectionNotFoundException">Thrown when the connection id is unknown/disabled.</exception>
    Task<int> ImportAsync(string connectionId, CancellationToken ct = default);
}

/// <summary>
/// 📥 Default schema importer for Postgres (<c>information_schema</c>) + SQLite (<c>PRAGMA table_info</c>)~ 💖.
/// </summary>
/// <remarks>
/// CopilotNote: Manual, on-demand, no versioning (D10 unchanged) — versioned auto-discovery is 2.4.b.P3.
/// The <c>connectionId</c>→404 mapping lives at the API layer (2.4.b.5); here an unknown connection
/// surfaces as <see cref="ConnectionNotFoundException"/> from the factory~ 🌸.
/// </remarks>
public sealed class CatalogSchemaImporter : ICatalogSchemaImporter
{
    private readonly IDbConnectionFactory connectionFactory;
    private readonly IWorkflowTableCatalog catalog;

    /// <summary>Initializes a new instance of the <see cref="CatalogSchemaImporter"/> class~ 📥.</summary>
    /// <param name="connectionFactory">The connection factory.</param>
    /// <param name="catalog">The table catalog to populate.</param>
    public CatalogSchemaImporter(IDbConnectionFactory connectionFactory, IWorkflowTableCatalog catalog)
    {
        this.connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    }

    /// <inheritdoc/>
    public async Task<int> ImportAsync(string connectionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);

        using var db = await this.connectionFactory.CreateAsync(connectionId, ct).ConfigureAwait(false);
        var providerName = db.DataProvider.Name;

        var tables =
            providerName.Contains("SQLite", StringComparison.OrdinalIgnoreCase) ? ReadSqlite(db)
            : providerName.Contains("Oracle", StringComparison.OrdinalIgnoreCase) ? ReadOracle(db)
            : providerName.StartsWith(ProviderName.SqlServer, StringComparison.OrdinalIgnoreCase) ? ReadSqlServer(db)
            : ReadPostgres(db);

        foreach (var table in tables)
        {
            await this.catalog.UpsertAsync(
                new WorkflowTableMetadata(connectionId, table.TableName, table.Schema, table.Columns),
                ct).ConfigureAwait(false);
        }

        return tables.Count;
    }

    // ── SQLite ───────────────────────────────────────────────────────────────────────────

    private static List<TableSchema> ReadSqlite(DataConnection db)
    {
        var tableNames = new List<string>();
        foreach (var row in Read(db, "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name"))
        {
            tableNames.Add(Convert.ToString(row["name"]) ?? string.Empty);
        }

        var result = new List<TableSchema>();
        foreach (var name in tableNames)
        {
            var columns = new List<WorkflowColumnMetadata>();
            var pkCount = 0;
            foreach (var col in Read(db, $"PRAGMA table_info(\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\")"))
            {
                if (Convert.ToInt64(col["pk"] ?? 0L) != 0)
                {
                    pkCount++;
                }
            }

            foreach (var col in Read(db, $"PRAGMA table_info(\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\")"))
            {
                var colName = Convert.ToString(col["name"]) ?? string.Empty;
                var dataType = Convert.ToString(col["type"]) ?? string.Empty;
                var notNull = Convert.ToInt64(col["notnull"] ?? 0L) != 0;
                var isPk = Convert.ToInt64(col["pk"] ?? 0L) != 0;

                // A single-column INTEGER PRIMARY KEY is the rowid alias → autoincrementing~ ⚡
                var isIdentity = isPk
                    && pkCount == 1
                    && dataType.Trim().Equals("INTEGER", StringComparison.OrdinalIgnoreCase);

                columns.Add(new WorkflowColumnMetadata(colName, dataType, !notNull, isPk, isIdentity));
            }

            result.Add(new TableSchema(name, null, columns));
        }

        return result;
    }

    // ── Postgres ─────────────────────────────────────────────────────────────────────────

    private static List<TableSchema> ReadPostgres(DataConnection db)
    {
        var pairs = new List<(string Schema, string Table)>();
        const string tablesSql =
            "SELECT table_schema, table_name FROM information_schema.tables "
            + "WHERE table_type = 'BASE TABLE' AND table_schema NOT IN ('pg_catalog','information_schema') "
            + "ORDER BY table_schema, table_name";
        foreach (var row in Read(db, tablesSql))
        {
            pairs.Add((Convert.ToString(row["table_schema"]) ?? "public", Convert.ToString(row["table_name"]) ?? string.Empty));
        }

        var result = new List<TableSchema>();
        foreach (var (schema, table) in pairs)
        {
            var columns = new List<WorkflowColumnMetadata>();
            const string pkSql =
                "SELECT kcu.column_name FROM information_schema.table_constraints tc "
                + "JOIN information_schema.key_column_usage kcu "
                + "  ON tc.constraint_name = kcu.constraint_name AND tc.table_schema = kcu.table_schema "
                + "WHERE tc.constraint_type = 'PRIMARY KEY' AND tc.table_schema = @s AND tc.table_name = @t";
            var pkColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in Read(db, pkSql, new DataParameter("s", schema), new DataParameter("t", table)))
            {
                pkColumns.Add(Convert.ToString(row["column_name"]) ?? string.Empty);
            }

            const string colsSql =
                "SELECT column_name, data_type, is_nullable, is_identity, column_default FROM information_schema.columns "
                + "WHERE table_schema = @s AND table_name = @t ORDER BY ordinal_position";
            foreach (var col in Read(db, colsSql, new DataParameter("s", schema), new DataParameter("t", table)))
            {
                var colName = Convert.ToString(col["column_name"]) ?? string.Empty;
                var dataType = Convert.ToString(col["data_type"]) ?? string.Empty;
                var nullable = string.Equals(Convert.ToString(col["is_nullable"]), "YES", StringComparison.OrdinalIgnoreCase);

                // GENERATED … AS IDENTITY, or the classic serial (nextval default)~ ⚡
                var isIdentity =
                    string.Equals(Convert.ToString(col["is_identity"]), "YES", StringComparison.OrdinalIgnoreCase)
                    || (Convert.ToString(col["column_default"]) ?? string.Empty)
                        .StartsWith("nextval(", StringComparison.OrdinalIgnoreCase);

                columns.Add(new WorkflowColumnMetadata(colName, dataType, nullable, pkColumns.Contains(colName), isIdentity));
            }

            result.Add(new TableSchema(table, schema, columns));
        }

        return result;
    }

    // ── SQL Server ───────────────────────────────────────────────────────────────────────

    private static List<TableSchema> ReadSqlServer(DataConnection db)
    {
        // From the catalog views and not INFORMATION_SCHEMA: only they know about identities. A type of the user's is shown as the one it is
        // made of. "timestamp" is no time here but a counter, so it gets its other name.
        const string sql =
            "SELECT s.name AS schema_name, t.name AS table_name, c.name AS column_name, "
            + "CASE COALESCE(b.name, u.name) WHEN 'timestamp' THEN 'rowversion' ELSE COALESCE(b.name, u.name) END AS data_type, "
            + "c.is_nullable, c.is_identity, "
            + "CAST(CASE WHEN EXISTS (SELECT 1 FROM sys.indexes i JOIN sys.index_columns k ON k.object_id = i.object_id AND k.index_id = i.index_id "
            + "WHERE i.object_id = t.object_id AND i.is_primary_key = 1 AND k.column_id = c.column_id) THEN 1 ELSE 0 END AS BIT) AS is_key "
            + "FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id JOIN sys.columns c ON c.object_id = t.object_id "
            + "JOIN sys.types u ON u.user_type_id = c.user_type_id "
            + "LEFT JOIN sys.types b ON u.is_user_defined = 1 AND b.user_type_id = c.system_type_id "
            + "WHERE t.is_ms_shipped = 0 ORDER BY s.name, t.name, c.column_id";
        return Read(db, sql)
            .GroupBy(row => (Schema: Convert.ToString(row["schema_name"]), Table: Convert.ToString(row["table_name"])))
            .Select(table => new TableSchema(
                table.Key.Table ?? string.Empty,
                table.Key.Schema,
                table.Select(c => new WorkflowColumnMetadata(
                    Convert.ToString(c["column_name"]) ?? string.Empty,
                    Convert.ToString(c["data_type"]) ?? string.Empty,
                    Convert.ToBoolean(c["is_nullable"]),
                    Convert.ToBoolean(c["is_key"]),
                    Convert.ToBoolean(c["is_identity"]))).ToList()))
            .ToList();
    }

    // ── 🅾️ Oracle ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Reads the current schema's tables from Oracle's data dictionary. Uses <c>USER_*</c> views so
    /// the import is scoped to the connecting user (no DBA grants needed) — identity columns come
    /// from <c>USER_TAB_COLS.IDENTITY_COLUMN</c> (12c+), falling back gracefully on older servers~ 🅾️.
    /// </summary>
    private static List<TableSchema> ReadOracle(DataConnection db)
    {
        var tableNames = new List<string>();
        const string tablesSql =
            "SELECT table_name FROM user_tables ORDER BY table_name";
        foreach (var row in Read(db, tablesSql))
        {
            tableNames.Add(Convert.ToString(row["TABLE_NAME"]) ?? string.Empty);
        }

        // Primary keys for every table in one hit~
        var pkByTable = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        const string pkSql =
            "SELECT c.table_name, cc.column_name FROM user_constraints c "
            + "JOIN user_cons_columns cc ON c.constraint_name = cc.constraint_name "
            + "WHERE c.constraint_type = 'P'";
        foreach (var row in Read(db, pkSql))
        {
            var table = Convert.ToString(row["TABLE_NAME"]) ?? string.Empty;
            var column = Convert.ToString(row["COLUMN_NAME"]) ?? string.Empty;
            if (!pkByTable.TryGetValue(table, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                pkByTable[table] = set;
            }

            set.Add(column);
        }

        var identityByTable = ReadOracleIdentityColumns(db);

        var result = new List<TableSchema>();
        foreach (var name in tableNames)
        {
            var columns = new List<WorkflowColumnMetadata>();
            const string colsSql =
                "SELECT column_name, data_type, nullable FROM user_tab_columns "
                + "WHERE table_name = :t ORDER BY column_id";
            foreach (var col in Read(db, colsSql, new DataParameter("t", name)))
            {
                var colName = Convert.ToString(col["COLUMN_NAME"]) ?? string.Empty;
                var dataType = Convert.ToString(col["DATA_TYPE"]) ?? string.Empty;
                var nullable = string.Equals(Convert.ToString(col["NULLABLE"]), "Y", StringComparison.OrdinalIgnoreCase);
                var isPk = pkByTable.TryGetValue(name, out var pks) && pks.Contains(colName);
                var isIdentity = identityByTable.TryGetValue(name, out var ids) && ids.Contains(colName);

                columns.Add(new WorkflowColumnMetadata(colName, dataType, nullable, isPk, isIdentity));
            }

            result.Add(new TableSchema(name, null, columns));
        }

        return result;
    }

    private static Dictionary<string, HashSet<string>> ReadOracleIdentityColumns(DataConnection db)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            const string sql =
                "SELECT table_name, column_name FROM user_tab_cols WHERE identity_column = 'YES'";
            foreach (var row in Read(db, sql))
            {
                var table = Convert.ToString(row["TABLE_NAME"]) ?? string.Empty;
                var column = Convert.ToString(row["COLUMN_NAME"]) ?? string.Empty;
                if (!map.TryGetValue(table, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    map[table] = set;
                }

                set.Add(column);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Pre-12c servers have no IDENTITY_COLUMN — import the rest rather than failing~ 🌸
        }

        return map;
    }

    // ── Reader helper ──────────────────────────────────────────────────────────────────────

    private static IEnumerable<IReadOnlyDictionary<string, object?>> Read(DataConnection db, string sql, params DataParameter[] parameters)
    {
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        using var reader = db.ExecuteReader(sql, parameters);
        IDataReader r = reader.Reader!;
        var fieldCount = r.FieldCount;
        while (r.Read())
        {
            var row = new Dictionary<string, object?>(fieldCount, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < fieldCount; i++)
            {
                var value = r.GetValue(i);
                row[r.GetName(i)] = value is DBNull ? null : value;
            }

            rows.Add(row);
        }

        return rows;
    }

    private sealed record TableSchema(string TableName, string? Schema, IReadOnlyList<WorkflowColumnMetadata> Columns);
}

