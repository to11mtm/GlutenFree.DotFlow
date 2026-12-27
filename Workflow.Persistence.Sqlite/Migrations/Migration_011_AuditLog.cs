// <copyright file="Migration_011_AuditLog.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Migrations;

using FluentMigrator;

/// <summary>Creates <c>audit_log</c>: who changed which workflow, and who cancelled which run. Rows are only added.</summary>
[Migration(11)]
public sealed class Migration_011_AuditLog : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        Execute.Sql(
            """
            CREATE TABLE audit_log (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                at TEXT NOT NULL,
                actor TEXT NULL,
                actor_verified INTEGER NOT NULL,
                action TEXT NOT NULL,
                target_type TEXT NOT NULL,
                target_id TEXT NOT NULL,
                workflow_revision INTEGER NULL,
                correlation_id TEXT NULL,
                details TEXT NOT NULL
            );
            """);
        Execute.Sql("CREATE INDEX ix_audit_log_target ON audit_log (target_type, target_id);");
        Execute.Sql("CREATE INDEX ix_audit_log_at ON audit_log (at);");
    }

    /// <inheritdoc/>
    public override void Down() => Delete.Table("audit_log");
}
