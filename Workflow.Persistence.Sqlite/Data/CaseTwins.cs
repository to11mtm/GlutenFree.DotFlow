// <copyright file="CaseTwins.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Data;

/// <summary>
/// Which row an id means in a table whose ids ignore case, but where rows from before that rule may differ
/// only in case (see <c>Migration_016_CaseInsensitiveIds</c>).
/// </summary>
internal static class CaseTwins
{
    /// <summary>The row with exactly this id; else the only row, whatever its casing; else none.</summary>
    /// <typeparam name="T">The entity.</typeparam>
    /// <param name="rows">Every row whose id equals <paramref name="id"/> when case is ignored.</param>
    /// <param name="idOf">Reads the id of a row.</param>
    /// <param name="id">The id asked for.</param>
    /// <returns>The row, or null if there is none or it isn't clear which one is meant.</returns>
    public static T? Pick<T>(IReadOnlyList<T> rows, Func<T, string> idOf, string id)
        where T : class
        => rows.FirstOrDefault(row => string.Equals(idOf(row), id, StringComparison.Ordinal))
           ?? (rows.Count == 1 ? rows[0] : null);
}
