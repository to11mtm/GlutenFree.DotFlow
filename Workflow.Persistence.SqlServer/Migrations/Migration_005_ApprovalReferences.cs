// <copyright file="Migration_005_ApprovalReferences.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Migrations;

using FluentMigrator;

/// <summary>
/// Adds the own references of approvals, what happens when two have the same, reminders, and how a run's last approval ended.
/// </summary>
[Migration(5)]
public sealed class Migration_005_ApprovalReferences : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        Execute.Sql("ALTER TABLE run_waits ADD reference NVARCHAR(200) COLLATE Latin1_General_100_BIN2 NULL;");
        Execute.Sql("ALTER TABLE run_waits ADD replaced_by UNIQUEIDENTIFIER NULL;");
        Execute.Sql("ALTER TABLE run_waits ADD remind_at DATETIMEOFFSET(7) NULL;");
        Execute.Sql("ALTER TABLE run_waits ADD reminder VARBINARY(MAX) NULL;");
        Execute.Sql("ALTER TABLE wait_types ADD replaces BIT NOT NULL CONSTRAINT df_wait_types_replaces DEFAULT 0;");
        Execute.Sql("ALTER TABLE executions ADD decision NVARCHAR(20) COLLATE Latin1_General_100_BIN2 NULL;");
        Execute.Sql("CREATE UNIQUE INDEX ux_run_waits_reference ON run_waits (wait_type, reference) WHERE reference IS NOT NULL;");
        Execute.Sql("CREATE INDEX ix_run_waits_remind_at ON run_waits (remind_at) WHERE remind_at IS NOT NULL;");
    }

    /// <inheritdoc/>
    public override void Down()
    {
        Execute.Sql("DROP INDEX ix_run_waits_remind_at ON run_waits;");
        Execute.Sql("DROP INDEX ux_run_waits_reference ON run_waits;");
        Execute.Sql("ALTER TABLE executions DROP COLUMN decision;");
        Execute.Sql("ALTER TABLE wait_types DROP CONSTRAINT df_wait_types_replaces;");
        Execute.Sql("ALTER TABLE wait_types DROP COLUMN replaces;");
        Execute.Sql("ALTER TABLE run_waits DROP COLUMN reminder;");
        Execute.Sql("ALTER TABLE run_waits DROP COLUMN remind_at;");
        Execute.Sql("ALTER TABLE run_waits DROP COLUMN replaced_by;");
        Execute.Sql("ALTER TABLE run_waits DROP COLUMN reference;");
    }
}
