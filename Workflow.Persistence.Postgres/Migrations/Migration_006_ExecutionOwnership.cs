// <copyright file="Migration_006_ExecutionOwnership.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Migrations;

using FluentMigrator;

/// <summary>
/// Creates <c>execution_ownership</c>: which cluster node owns each unfinished execution, plus the
/// encrypted checkpoint of resumable ones. Numbered 6 because 5 is taken by a parallel change.
/// </summary>
[Migration(6)]
public sealed class Migration_006_ExecutionOwnership : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        Create.Table("execution_ownership")
            .WithColumn("execution_id").AsGuid().NotNullable().PrimaryKey("pk_execution_ownership")
            .WithColumn("workflow_id").AsGuid().NotNullable()
            .WithColumn("owner").AsString().NotNullable()
            .WithColumn("resumable").AsBoolean().NotNullable()
            .WithColumn("sequence").AsInt64().NotNullable().WithDefaultValue(0)
            .WithColumn("checkpoint").AsCustom("BYTEA").Nullable()
            .WithColumn("updated_at").AsCustom("TIMESTAMPTZ").NotNullable().WithDefault(SystemMethods.CurrentUTCDateTime);
    }

    /// <inheritdoc/>
    public override void Down()
    {
        Delete.Table("execution_ownership");
    }
}
