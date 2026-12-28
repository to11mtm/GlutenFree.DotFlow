// <copyright file="UniqueIndex.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Data;

using Npgsql;

/// <summary>
/// Writes to tables whose unique index is on <c>lower(...)</c>. linq2db's upserts can only name columns as the conflict, so here the
/// index itself decides who was first, by refusing the other one. That holds without a lock, and also beside older servers.
/// </summary>
internal static class UniqueIndex
{
    /// <summary>Changes the row, or adds it if there is none.</summary>
    /// <param name="update">Changes it in one statement, and returns the number of rows.</param>
    /// <param name="insert">Adds it in one statement.</param>
    /// <returns>A task that ends when the row is as wanted.</returns>
    public static async Task UpdateOrInsertAsync(Func<Task<int>> update, Func<Task<int>> insert)
    {
        // Again only if somebody else added the row in between: then there is one to change, unless it was deleted again.
        while (await update().ConfigureAwait(false) == 0 && !await TryInsertAsync(insert).ConfigureAwait(false))
        {
        }
    }

    /// <summary>Adds a row, unless there is one.</summary>
    /// <param name="insert">Adds it in one statement, outside a transaction, and returns the number of rows.</param>
    /// <returns>Whether it was added.</returns>
    public static async Task<bool> TryInsertAsync(Func<Task<int>> insert)
    {
        try
        {
            return await insert().ConfigureAwait(false) == 1;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return false;
        }
    }
}
