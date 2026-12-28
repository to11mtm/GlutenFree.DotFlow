// <copyright file="PostgresFunctions.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Data;

using LinqToDB;
using LinqToDB.SqlQuery;

/// <summary>What Postgres can compute and linq2db has no fitting method for. For queries only.</summary>
internal static class PostgresFunctions
{
    /// <summary>Postgres's clock at this moment; <c>now()</c> would be the start of the transaction.</summary>
    /// <returns>Nothing outside a query.</returns>
    [Sql.Expression("clock_timestamp()", ServerSideOnly = true, IsNullable = Sql.IsNullableType.NotNullable)]
    public static DateTimeOffset Clock() => throw new InvalidOperationException("For queries only.");

    /// <summary>Postgres's clock, some seconds from now.</summary>
    /// <param name="seconds">How many.</param>
    /// <returns>Nothing outside a query.</returns>
    [Sql.Expression("(clock_timestamp() + {0} * interval '1 second')", ServerSideOnly = true, IsNullable = Sql.IsNullableType.NotNullable)]
    public static DateTimeOffset ClockPlus(double seconds) => throw new InvalidOperationException("For queries only.");

    /// <summary>
    /// Whether two texts have the same lower case in Postgres, as in the unique indexes. Comparing <c>ToLower()</c> won't do:
    /// linq2db computes it in .NET when the argument is a value, and .NET disagrees with Postgres about some letters.
    /// </summary>
    /// <param name="column">The column.</param>
    /// <param name="value">The value.</param>
    /// <returns>Nothing outside a query.</returns>
    [Sql.Expression("lower({0}) = lower({1})", ServerSideOnly = true, IsPredicate = true, Precedence = Precedence.Comparison)]
    public static bool EqualIgnoringCase(string column, string value) => throw new InvalidOperationException("For queries only.");

    /// <summary>The number of an advisory lock that has a name.</summary>
    /// <param name="name">The name.</param>
    /// <returns>Nothing outside a query.</returns>
    [Sql.Expression("hashtextextended({0}, 0)", ServerSideOnly = true, IsNullable = Sql.IsNullableType.NotNullable)]
    public static long LockKey(string name) => throw new InvalidOperationException("For queries only.");

    /// <summary>
    /// Waits until nobody else has an advisory lock, and takes it until the end of the transaction. A statement sees what was committed when it
    /// began, before it waited: so what relies on the lock has to be another statement.
    /// </summary>
    /// <param name="key">Which lock.</param>
    /// <returns>Nothing outside a query. In one, false: the function itself returns nothing that could be read.</returns>
    [Sql.Expression("pg_advisory_xact_lock({0}) IS NULL", ServerSideOnly = true, IsPredicate = true, Precedence = Precedence.Comparison)]
    public static bool LockUntilCommit(long key) => throw new InvalidOperationException("For queries only.");

    /// <summary>Like <see cref="LockUntilCommit"/>, but until the session ends.</summary>
    /// <param name="key">Which lock.</param>
    /// <returns>Nothing outside a query.</returns>
    [Sql.Expression("pg_advisory_lock({0}) IS NULL", ServerSideOnly = true, IsPredicate = true, Precedence = Precedence.Comparison)]
    public static bool LockForSession(long key) => throw new InvalidOperationException("For queries only.");

    /// <summary>A column that has a value in all rows in question, though it could be NULL.</summary>
    /// <param name="column">The column.</param>
    /// <returns>Nothing outside a query.</returns>
    [Sql.Expression("{0}", ServerSideOnly = true, IsNullable = Sql.IsNullableType.NotNullable)]
    public static Guid NotNull(Guid? column) => throw new InvalidOperationException("For queries only.");

    /// <summary>Whether an array has all of some values. A GIN index on the column helps.</summary>
    /// <param name="column">The column. A row without an array has none of them.</param>
    /// <param name="values">The values.</param>
    /// <returns>Nothing outside a query.</returns>
    [Sql.Expression("{0} @> {1}::text[]", ServerSideOnly = true, IsPredicate = true, Precedence = Precedence.Comparison)]
    public static bool ContainsAll(string[]? column, string[] values) => throw new InvalidOperationException("For queries only.");
}
