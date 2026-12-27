// <copyright file="Migration_011_ExecutionBeginToken.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Migrations;

using FluentMigrator;

/// <summary>Adds <c>executions.begin_token</c>: which executor began a run, so that only one of them runs it.</summary>
[Migration(11)]
public sealed class Migration_011_ExecutionBeginToken : Migration
{
    /// <inheritdoc/>
    public override void Up()
        => Execute.Sql("ALTER TABLE executions ADD COLUMN begin_token UUID NULL;");

    /// <inheritdoc/>
    public override void Down() => Delete.Column("begin_token").FromTable("executions");
}
