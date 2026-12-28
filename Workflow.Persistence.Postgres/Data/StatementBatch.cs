// <copyright file="StatementBatch.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Data;

using LinqToDB;
using LinqToDB.Data;

/// <summary>Sends several statements that linq2db made in one round trip.</summary>
internal static class StatementBatch
{
    /// <summary>
    /// Runs the statements one after the other, all or none. Without a transaction of the connection, they are one of their own. Each sees
    /// what was committed when it began, so a lock has to be a statement of its own before those that rely on it, not a part of them.
    /// </summary>
    /// <param name="db">The connection.</param>
    /// <param name="statements">What to run: <c>ToSqlQuery()</c> of queries, updates and inserts.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that ends when they are done, and committed if there was no transaction.</returns>
    public static async Task ExecuteTogetherAsync(this WorkflowDataConnection db, IEnumerable<QuerySql> statements, CancellationToken ct)
    {
        var connection = await db.OpenDbConnectionAsync(ct).ConfigureAwait(false);
        await using var batch = connection.CreateBatch();
        batch.Transaction = db.Transaction;
        foreach (var statement in statements)
        {
            var command = batch.CreateBatchCommand();
            command.CommandText = statement.Sql;
            foreach (var value in statement.Parameters)
            {
                var parameter = command.CreateParameter();
                db.DataProvider.SetParameter(db, parameter, value.Name!, value.DbDataType, value.Value);
                command.Parameters.Add(parameter);
            }

            batch.BatchCommands.Add(command);
        }

        await batch.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
