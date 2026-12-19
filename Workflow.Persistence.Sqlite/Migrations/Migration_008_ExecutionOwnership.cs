// <copyright file="Migration_008_ExecutionOwnership.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Migrations;

using FluentMigrator;

/// <summary>
/// Creates <c>execution_ownership</c>: which cluster node owns each unfinished execution, plus the
/// encrypted checkpoint of resumable ones. Numbered 8 because 7 is taken by a parallel change.
/// </summary>
[Migration(8)]
public sealed class Migration_008_ExecutionOwnership : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        Execute.Sql(
            """
            CREATE TABLE execution_ownership (
                execution_id TEXT NOT NULL PRIMARY KEY,
                workflow_id TEXT NOT NULL,
                owner TEXT NOT NULL,
                resumable INTEGER NOT NULL,
                sequence INTEGER NOT NULL DEFAULT 0,
                checkpoint BLOB NULL,
                updated_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
            );
            """);
    }

    /// <inheritdoc/>
    public override void Down()
    {
        Delete.Table("execution_ownership");
    }
}
