// <copyright file="DbSingleOpExecutor.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Database.Internal;

using System;
using System.Globalization;
using LinqToDB;
using LinqToDB.Data;
using Microsoft.Extensions.Logging;

/// <summary>
/// 🧷 Runs a single parameterised statement and resolves an optional provider-aware
/// last-insert id — shared by <c>DatabaseExecuteModule</c> (2.4.a.2) and
/// <c>DatabaseTransactionModule</c> (2.4.a.3)~ ✨.
/// </summary>
/// <remarks>
/// CopilotNote: Phase 2.4.a.3 folded this out of the execute module so both modules resolve
/// <c>lastInsertId</c> identically. SQLite → <c>last_insert_rowid()</c> on the same open
/// connection; Postgres → the first column of a user-supplied <c>RETURNING</c> clause (Q12 —
/// no auto-rewrite); SQL Server → <c>SCOPE_IDENTITY()</c>, or a user-supplied <c>OUTPUT</c> clause. This is also the seam a future true-prepared batch path can plug into~ 🌸.
/// </remarks>
public static class DbSingleOpExecutor
{
    /// <summary>
    /// Executes <paramref name="sql"/> with <paramref name="parameters"/> and returns the
    /// affected-row count plus an optional last-insert id~ 🆔.
    /// </summary>
    /// <param name="db">The open connection (inside a transaction when called by the transaction module).</param>
    /// <param name="sql">The verbatim SQL.</param>
    /// <param name="parameters">Bound parameters (may be empty).</param>
    /// <param name="expectLastInsertId">Whether to resolve a last-insert id.</param>
    /// <param name="logger">Logger for provider-specific warnings.</param>
    /// <returns>The affected row count and the resolved last-insert id (or null).</returns>
    public static (int AffectedRows, long? LastInsertId) Execute(
        DataConnection db,
        string sql,
        DataParameter[] parameters,
        bool expectLastInsertId,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(db);

        var isPostgres = db.DataProvider.Name.Contains("PostgreSQL", StringComparison.OrdinalIgnoreCase);

        // 🐘 Postgres: the id (if any) rides on a user-supplied RETURNING clause (Q12 — no auto-rewrite).
        // Read it via a reader so both the returned value AND the row count are captured~
        if (expectLastInsertId && isPostgres)
        {
            long? returningId = null;
            var rowCount = 0;
            using var reader = db.ExecuteReader(sql, parameters);
            var r = reader.Reader!;
            while (r.Read())
            {
                rowCount++;
                if (returningId is null && r.FieldCount > 0)
                {
                    var value = r.GetValue(0);
                    if (value is not DBNull)
                    {
                        returningId = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                    }
                }
            }

            if (returningId is null)
            {
                logger.LogWarning(
                    "⚠️ expectLastInsertId was set but the Postgres statement returned no RETURNING value — lastInsertId is null. Add 'RETURNING id' to your INSERT~ 🌸");
            }

            return (rowCount, returningId);
        }

        if (expectLastInsertId && db.DataProvider.Name.StartsWith(ProviderName.SqlServer, StringComparison.OrdinalIgnoreCase))
        {
            return ExecuteOnSqlServer(db, sql, parameters);
        }

        var affected = db.Execute(sql, parameters);

        if (!expectLastInsertId)
        {
            return (affected, null);
        }

        // 🪶 SQLite: last_insert_rowid() on the SAME open connection~
        long? lastId = db.Execute<long?>("SELECT last_insert_rowid()");
        return (affected, lastId);
    }

    // SCOPE_IDENTITY() knows only about its own batch, so it goes along with the statement: a query of its own would get NULL. On a line of
    // its own, because the statement may end with a comment. A statement with an OUTPUT clause has said itself which id it means.
    private static (int AffectedRows, long? LastInsertId) ExecuteOnSqlServer(DataConnection db, string sql, DataParameter[] parameters)
    {
        const string Identity = "dotflow_scope_identity";
        long? id = null;
        using var data = db.ExecuteReader($"{sql}\n;SELECT CAST(SCOPE_IDENTITY() AS BIGINT) AS {Identity}", parameters);
        var reader = data.Reader!;
        do
        {
            var isIdentity = reader.FieldCount == 1 && reader.GetName(0) == Identity;
            if (reader.Read() && !reader.IsDBNull(0) && (!isIdentity || id is null))
            {
                id = Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
            }
        }
        while (reader.NextResult());

        return (Math.Max(0, reader.RecordsAffected), id);
    }
}
