// <copyright file="Migration_004_WaitQuestions.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Migrations;

using FluentMigrator;

/// <summary>Adds to <c>run_waits</c> what an approval asks. Other waits, and those from before, have none.</summary>
[Migration(4)]
public sealed class Migration_004_WaitQuestions : Migration
{
    /// <inheritdoc/>
    public override void Up() => Execute.Sql("ALTER TABLE run_waits ADD question VARBINARY(MAX) NULL;");

    /// <inheritdoc/>
    public override void Down() => Execute.Sql("ALTER TABLE run_waits DROP COLUMN question;");
}
