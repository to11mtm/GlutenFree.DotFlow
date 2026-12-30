// <copyright file="Migration_019_ApprovalReferences.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Migrations;

using FluentMigrator;

/// <summary>
/// Adds the own references of approvals, what happens when two have the same, reminders, and how a run's last approval ended.
/// </summary>
[Migration(19)]
public sealed class Migration_019_ApprovalReferences : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        Execute.Sql("ALTER TABLE run_waits ADD COLUMN reference TEXT NULL;");
        Execute.Sql("ALTER TABLE run_waits ADD COLUMN replaced_by UUID NULL;");
        Execute.Sql("ALTER TABLE run_waits ADD COLUMN remind_at TIMESTAMPTZ NULL;");
        Execute.Sql("ALTER TABLE run_waits ADD COLUMN reminder BYTEA NULL;");
        Execute.Sql("ALTER TABLE wait_types ADD COLUMN replaces BOOLEAN NOT NULL DEFAULT FALSE;");
        Execute.Sql("ALTER TABLE executions ADD COLUMN decision TEXT NULL;");
        Execute.Sql("CREATE UNIQUE INDEX ux_run_waits_reference ON run_waits (wait_type, reference) WHERE reference IS NOT NULL;");
        Execute.Sql("CREATE INDEX ix_run_waits_remind_at ON run_waits (remind_at) WHERE remind_at IS NOT NULL;");
    }

    /// <inheritdoc/>
    public override void Down()
    {
        Execute.Sql("DROP INDEX ix_run_waits_remind_at;");
        Execute.Sql("DROP INDEX ux_run_waits_reference;");
        Execute.Sql("ALTER TABLE executions DROP COLUMN decision;");
        Execute.Sql("ALTER TABLE wait_types DROP COLUMN replaces;");
        Execute.Sql("ALTER TABLE run_waits DROP COLUMN reminder;");
        Execute.Sql("ALTER TABLE run_waits DROP COLUMN remind_at;");
        Execute.Sql("ALTER TABLE run_waits DROP COLUMN replaced_by;");
        Execute.Sql("ALTER TABLE run_waits DROP COLUMN reference;");
    }
}
