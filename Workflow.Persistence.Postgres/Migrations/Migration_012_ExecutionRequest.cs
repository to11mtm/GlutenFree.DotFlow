// <copyright file="Migration_012_ExecutionRequest.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Migrations;

using FluentMigrator;

/// <summary>What the caller told about a run: its idempotency key (at most one run each), reference and person.</summary>
[Migration(12)]
public sealed class Migration_012_ExecutionRequest : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        Execute.Sql("ALTER TABLE executions ADD COLUMN request_caller TEXT NULL;");
        Execute.Sql("ALTER TABLE executions ADD COLUMN request_key TEXT NULL;");
        Execute.Sql("ALTER TABLE executions ADD COLUMN request_salt TEXT NULL;");
        Execute.Sql("ALTER TABLE executions ADD COLUMN request_hash TEXT NULL;");
        Execute.Sql("ALTER TABLE executions ADD COLUMN correlation_id TEXT NULL;");
        Execute.Sql("ALTER TABLE executions ADD COLUMN on_behalf_of TEXT NULL;");
        Execute.Sql("CREATE UNIQUE INDEX ux_executions_request ON executions (request_caller, request_key) WHERE request_key IS NOT NULL;");
        Execute.Sql("CREATE INDEX ix_executions_correlation ON executions (correlation_id) WHERE correlation_id IS NOT NULL;");
    }

    /// <inheritdoc/>
    public override void Down()
    {
        Execute.Sql("DROP INDEX ux_executions_request;");
        Execute.Sql("DROP INDEX ix_executions_correlation;");
        foreach (var column in new[] { "request_caller", "request_key", "request_salt", "request_hash", "correlation_id", "on_behalf_of" })
        {
            Delete.Column(column).FromTable("executions");
        }
    }
}
