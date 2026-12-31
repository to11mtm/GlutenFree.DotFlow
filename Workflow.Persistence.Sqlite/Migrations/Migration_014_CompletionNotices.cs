// <copyright file="Migration_014_CompletionNotices.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Migrations;

using FluentMigrator;

/// <summary>Creates <c>completion_notices</c>: who is to be told that a run ended. One row for each run that asked for it.</summary>
[Migration(14)]
public sealed class Migration_014_CompletionNotices : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        Execute.Sql("ALTER TABLE executions ADD COLUMN callback_endpoint TEXT NULL;");
        Execute.Sql(
            """
            CREATE TABLE completion_notices (
                id TEXT NOT NULL PRIMARY KEY,
                execution_id TEXT NOT NULL UNIQUE,
                endpoint TEXT NOT NULL,
                payload TEXT NOT NULL,
                state TEXT NOT NULL,
                created_at TEXT NOT NULL,
                since TEXT NOT NULL,
                attempts INTEGER NOT NULL,
                next_attempt_at TEXT NOT NULL,
                last_error TEXT NULL,
                delivered_at TEXT NULL,
                lease TEXT NULL
            );
            """);
        Execute.Sql("CREATE INDEX ix_completion_notices_due ON completion_notices (endpoint, next_attempt_at) WHERE state = 'Waiting';");
        Execute.Sql("CREATE INDEX ix_completion_notices_state ON completion_notices (state, created_at);");
    }

    /// <inheritdoc/>
    public override void Down()
    {
        Delete.Table("completion_notices");
        Delete.Column("callback_endpoint").FromTable("executions");
    }
}
