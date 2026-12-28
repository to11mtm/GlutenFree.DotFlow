// <copyright file="ApplicationLock.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data;

using System.Data;
using LinqToDB;
using LinqToDB.Data;

/// <summary>Locks with a name of our own, for what is no row, or not yet.</summary>
internal static class ApplicationLock
{
    /// <summary>Waits until nobody else has the lock, and takes it.</summary>
    /// <param name="db">The connection.</param>
    /// <param name="name">Its name, up to 255 characters.</param>
    /// <param name="untilCommit">Whether it ends with the transaction. If not, it ends with the session.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that ends when the lock is taken.</returns>
    public static async Task TakeApplicationLockAsync(this WorkflowDataConnection db, string name, bool untilCommit, CancellationToken ct)
    {
        var result = new DataParameter("Result", 0, DataType.Int32) { Direction = ParameterDirection.ReturnValue };
        await db.ExecuteProcAsync(
            "sp_getapplock",
            ct,
            new DataParameter("Resource", name, DataType.NVarChar),
            new DataParameter("LockMode", "Exclusive", DataType.VarChar),
            new DataParameter("LockOwner", untilCommit ? "Transaction" : "Session", DataType.VarChar),
            new DataParameter("LockTimeout", -1, DataType.Int32),
            result).ConfigureAwait(false);

        // It reports a failure this way instead of raising an error.
        if (result.Value is not (int and >= 0))
        {
            throw new InvalidOperationException($"The lock '{name}' couldn't be taken (sp_getapplock: {result.Value}).");
        }
    }
}
