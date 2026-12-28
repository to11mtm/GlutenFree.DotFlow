// <copyright file="SqlServerFunctions.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data;

using System.Linq.Expressions;
using LinqToDB;
using LinqToDB.DataProvider.SqlServer;

/// <summary>What SQL Server can compute and linq2db has no fitting method for. For queries only.</summary>
internal static class SqlServerFunctions
{
    // The collation of our columns. That of OPENJSON is another one that also tells everything apart, but the two can't be compared as they are.
    private const string Exact = "Latin1_General_100_BIN2";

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
    /// Whether an id is one of some; a row without an id is none of them. <c>Contains</c> would write the ids into the statement, and SQL Server would have to compile each one anew:
    /// measured, that made reading several together slower than one by one.
    /// </summary>
    /// <param name="column">The column.</param>
    /// <param name="ids">The ids, as a JSON array.</param>
    /// <returns>Nothing outside a query.</returns>
    [ExpressionMethod(nameof(IsOneOfIds))]
    public static bool IsOneOf(Guid? column, string ids) => throw new InvalidOperationException("For queries only.");

    /// <summary>Whether a text is one of some, for the same reason.</summary>
    /// <param name="column">The column.</param>
    /// <param name="texts">The texts, as a JSON array.</param>
    /// <returns>Nothing outside a query.</returns>
    [ExpressionMethod(nameof(IsOneOfTexts))]
    public static bool IsOneOf(string column, string texts) => throw new InvalidOperationException("For queries only.");

    /// <summary>
    /// A column that has a value in all rows in question, though it could be NULL. Otherwise linq2db adds "or both are NULL" to a comparison, and then
    /// SQL Server can't look the value up in an index.
    /// </summary>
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
    [ExpressionMethod(nameof(HasAll))]
    public static bool ContainsAll(string? column, string values) => throw new InvalidOperationException("For queries only.");

    private static Expression<Func<Guid?, string, bool>> IsOneOfIds()
        => (column, ids) => SqlFn.OpenJson(ids).Select(id => Sql.Convert<Guid, string?>(id.Value)).Contains(NotNull(column));

    private static Expression<Func<string, string, bool>> IsOneOfTexts()
        => (column, texts) => SqlFn.OpenJson(texts).Select(text => Sql.Collate(text.Value, Exact)).Contains(column);

    private static Expression<Func<string?, string, bool>> HasAll()
        => (column, values) => column != null
            && !SqlFn.OpenJson(values).Any(wanted => !SqlFn.OpenJson(column).Any(has =>
                has.Value == Sql.Collate(wanted.Value, Exact) && SqlFn.DataLength(has.Value) == SqlFn.DataLength(wanted.Value)));
}
