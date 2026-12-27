// <copyright file="SqliteFunctions.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Data;

using LinqToDB;

/// <summary>What SQLite can compute and linq2db has no method for. For queries only.</summary>
internal static class SqliteFunctions
{
    /// <summary>The SQL of <see cref="UnixMilliseconds"/>.</summary>
    public const string UnixMillisecondsSql = "CAST((julianday('now') - 2440587.5) * 86400000 AS INTEGER)";

    /// <summary>SQLite's clock in Unix milliseconds.</summary>
    /// <returns>Nothing outside a query.</returns>
    [Sql.Expression(UnixMillisecondsSql, ServerSideOnly = true, IsNullable = Sql.IsNullableType.NotNullable)]
    public static long UnixMilliseconds() => throw new InvalidOperationException("For queries only.");

    /// <summary>SQLite's clock as text, in the format that <c>execution_ownership.updated_at</c> has by default.</summary>
    /// <returns>Nothing outside a query.</returns>
    [Sql.Expression("strftime('%Y-%m-%dT%H:%M:%fZ', 'now')", ServerSideOnly = true, IsNullable = Sql.IsNullableType.NotNullable)]
    public static string UtcText() => throw new InvalidOperationException("For queries only.");
}
