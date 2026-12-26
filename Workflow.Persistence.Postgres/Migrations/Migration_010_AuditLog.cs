// <copyright file="Migration_010_AuditLog.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Migrations;

using FluentMigrator;

/// <summary>Creates <c>audit_log</c>: who changed which workflow, and who cancelled which run. Rows are only added.</summary>
[Migration(10)]
public sealed class Migration_010_AuditLog : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        Execute.Sql(
            """
            CREATE TABLE audit_log (
                id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                at TIMESTAMPTZ NOT NULL,
                actor TEXT NULL,
                actor_verified BOOLEAN NOT NULL,
                action TEXT NOT NULL,
                target_type TEXT NOT NULL,
                target_id UUID NOT NULL,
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
