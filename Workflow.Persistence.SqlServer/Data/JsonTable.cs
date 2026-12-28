// <copyright file="JsonTable.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data;

using System.Globalization;
using System.Linq.Expressions;
using System.Text.Encodings.Web;
using System.Text.Json;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;

/// <summary>Rows in memory as a source for queries, sent to SQL Server as one JSON parameter.</summary>
/// <remarks>
/// <para>For any mapped class: names and types of the columns come from the mapping. linq2db can read JSON with <c>SqlFn.OpenJson</c>, but not
/// into columns with types, and <c>SqlFn.JsonValue</c> ends at 4,000 characters. So this is the one place that writes that part, and everything
/// around it is LINQ.</para>
/// <para>Why not <c>BulkCopy</c>: with a parameter for each value, each number of rows is another statement that SQL Server has to compile. Measured
/// with 100 node records: 26 ms, against 4 ms this way.</para>
/// </remarks>
internal static class JsonTable
{
    // The standard encoder writes each quote as six characters, and the values are often JSON themselves.
    private static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Makes rows usable in a query.</summary>
    /// <typeparam name="T">A mapped class.</typeparam>
    /// <param name="db">The connection.</param>
    /// <param name="rows">The rows.</param>
    /// <returns>The rows, in the database.</returns>
    public static IQueryable<T> FromJson<T>(this IDataContext db, IReadOnlyCollection<T> rows)
        where T : class
        => db.FromSql<T>(Shape<T>.Source, new DataParameter("rows", JsonSerializer.Serialize(rows, Options), DataType.NVarChar));

    /// <summary>Inserts rows with one statement, so all or none. The database makes the identities.</summary>
    /// <typeparam name="T">A mapped class.</typeparam>
    /// <param name="table">The table.</param>
    /// <param name="rows">The rows.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many were inserted.</returns>
    public static Task<int> InsertAllAsync<T>(this ITable<T> table, IReadOnlyCollection<T> rows, CancellationToken ct = default)
        where T : class
        => table.DataContext.FromJson(rows).InsertAsync(table, Shape<T>.Copy, ct);

    // What the mapping says about a class.
    private static class Shape<T>
        where T : class
    {
        private static readonly IReadOnlyList<ColumnDescriptor> Columns = MappingSchema.Default.GetEntityDescriptor(typeof(T)).Columns;

        // {0} is the parameter.
        public static string Source { get; } = "SELECT * FROM OPENJSON({0}) WITH ("
            + string.Join(", ", Columns.Select(c => string.Create(CultureInfo.InvariantCulture, $"[{c.ColumnName}] {TypeOf(c)} '$.{c.MemberName}'")))
            + ")";

        // row => new T { A = row.A, ... }, without the identity.
        public static Expression<Func<T, T>> Copy { get; } = MakeCopy();

        private static Expression<Func<T, T>> MakeCopy()
        {
            var row = Expression.Parameter(typeof(T), "row");
            var values = Columns
                .Where(c => !c.IsIdentity)
                .Select(c => Expression.Bind(c.MemberInfo, Expression.MakeMemberAccess(row, c.MemberInfo)));
            return Expression.Lambda<Func<T, T>>(Expression.MemberInit(Expression.New(typeof(T)), values), row);
        }

        // Texts have no length here, so that the table refuses one that is too long, instead of this cutting it off.
        private static string TypeOf(ColumnDescriptor column)
        {
            var type = Nullable.GetUnderlyingType(column.MemberType) ?? column.MemberType;
            return type == typeof(string) ? "NVARCHAR(MAX)"
                : type == typeof(Guid) ? "UNIQUEIDENTIFIER"
                : type == typeof(DateTimeOffset) ? "DATETIMEOFFSET(7)"
                : type == typeof(int) ? "INT"
                : type == typeof(long) ? "BIGINT"
                : type == typeof(bool) ? "BIT"
                : type == typeof(byte[]) ? "VARBINARY(MAX)"
                : throw new NotSupportedException($"{typeof(T).Name}.{column.MemberName}: {type.Name} has no column type here yet.");
        }
    }
}
