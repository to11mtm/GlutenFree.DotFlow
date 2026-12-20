// <copyright file="Migration_009_WorkflowRevisions.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Migrations;

using FluentMigrator;

/// <summary>
/// Creates <c>workflow_revisions</c>: every saved version of every workflow. Existing workflows become
/// revision 1. Runs record the revision they used; it stays null for runs from before.
/// </summary>
[Migration(9)]
public sealed class Migration_009_WorkflowRevisions : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        Execute.Sql(
            """
            CREATE TABLE workflow_revisions (
                workflow_id UUID NOT NULL,
                revision INTEGER NOT NULL,
                definition JSONB NOT NULL,
                version_label TEXT NOT NULL,
                saved_at TIMESTAMPTZ NOT NULL,
                saved_by TEXT NULL,
                PRIMARY KEY (workflow_id, revision)
            );
            """);
        Execute.Sql("ALTER TABLE workflows ADD COLUMN revision INTEGER NOT NULL DEFAULT 1;");
        Execute.Sql("ALTER TABLE executions ADD COLUMN workflow_revision INTEGER NULL;");
        Execute.Sql(
            """
            INSERT INTO workflow_revisions (workflow_id, revision, definition, version_label, saved_at, saved_by)
            SELECT id, 1, definition, version, updated_at, NULL FROM workflows;
            """);
    }

    /// <inheritdoc/>
    public override void Down()
    {
        Delete.Column("workflow_revision").FromTable("executions");
        Delete.Column("revision").FromTable("workflows");
        Delete.Table("workflow_revisions");
    }
}
