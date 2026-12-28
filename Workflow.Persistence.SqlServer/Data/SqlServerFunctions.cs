// <copyright file="SqlServerFunctions.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data;

using LinqToDB;
using LinqToDB.SqlQuery;

/// <summary>What SQL Server can compute and linq2db has no fitting method for. For queries only.</summary>
internal static class SqlServerFunctions
{
    /// <summary>SQL Server's clock when the statement began, in UTC. <c>CURRENT_TIMESTAMP</c> would be local time without an offset.</summary>
    /// <returns>Nothing outside a query.</returns>
    [Sql.Expression("TODATETIMEOFFSET(SYSUTCDATETIME(), 0)", ServerSideOnly = true, IsNullable = Sql.IsNullableType.NotNullable)]
    public static DateTimeOffset Clock() => throw new InvalidOperationException("For queries only.");

    /// <summary>SQL Server's clock, some time from now. In two parts, because <c>DATEADD</c> takes no more than an <c>int</c>.</summary>
    /// <param name="seconds">Whole seconds.</param>
    /// <param name="milliseconds">Milliseconds on top.</param>
    /// <returns>Nothing outside a query.</returns>
    [Sql.Expression("DATEADD(millisecond, {1}, DATEADD(second, {0}, TODATETIMEOFFSET(SYSUTCDATETIME(), 0)))", ServerSideOnly = true, IsNullable = Sql.IsNullableType.NotNullable)]
    public static DateTimeOffset ClockPlus(int seconds, int milliseconds) => throw new InvalidOperationException("For queries only.");

    /// <summary>
    /// Whether an id is one of some. <c>Contains</c> would write the ids into the statement, and SQL Server would have to compile each one anew:
    /// measured, that made reading several together slower than one by one.
    /// </summary>
    /// <param name="column">The column.</param>
    /// <param name="ids">The ids, as a JSON array.</param>
    /// <returns>Nothing outside a query.</returns>
    [Sql.Expression("{0} IN (SELECT CAST([value] AS UNIQUEIDENTIFIER) FROM OPENJSON({1}))", ServerSideOnly = true, IsPredicate = true, Precedence = Precedence.Comparison)]
    public static bool IsOneOf(Guid? column, string ids) => throw new InvalidOperationException("For queries only.");

    /// <summary>Whether a text is one of some, for the same reason.</summary>
    /// <param name="column">The column.</param>
    /// <param name="texts">The texts, as a JSON array.</param>
    /// <returns>Nothing outside a query.</returns>
    [Sql.Expression("{0} IN (SELECT [value] COLLATE Latin1_General_100_BIN2 FROM OPENJSON({1}))", ServerSideOnly = true, IsPredicate = true, Precedence = Precedence.Comparison)]
    public static bool IsOneOfTexts(string column, string texts) => throw new InvalidOperationException("For queries only.");

    /// <summary>A column that has a value in all rows in question, though it could be NULL.</summary>
    /// <param name="column">The column.</param>
    /// <returns>Nothing outside a query.</returns>
    [Sql.Expression("{0}", ServerSideOnly = true, IsNullable = Sql.IsNullableType.NotNullable)]
    public static Guid NotNull(Guid? column) => throw new InvalidOperationException("For queries only.");

    /// <summary>
    /// Whether a JSON array of texts has all of some values. The lengths are compared too, because <c>=</c> ignores spaces at the end.
    /// </summary>
    /// <param name="column">The column. A row without an array has none of them.</param>
    /// <param name="values">The values, as a JSON array.</param>
    /// <returns>Nothing outside a query.</returns>
    [Sql.Expression(
        "({0} IS NOT NULL AND NOT EXISTS (SELECT 1 FROM OPENJSON({1}) wanted WHERE NOT EXISTS (SELECT 1 FROM OPENJSON({0}) has "
        + "WHERE has.[value] = wanted.[value] COLLATE Latin1_General_100_BIN2 AND DATALENGTH(has.[value]) = DATALENGTH(wanted.[value]))))",
        ServerSideOnly = true,
        IsPredicate = true,
        Precedence = Precedence.Primary)]
    public static bool ContainsAll(string? column, string values) => throw new InvalidOperationException("For queries only.");
}
