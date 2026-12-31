// <copyright file="Migration_015_ErrorsOfAnyLength.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Migrations;

using FluentMigrator;

/// <summary>
/// Lets the error of a run or node have any length, as in SQLite. With a limit, a run that failed with a longer one could
/// never be ended.
/// </summary>
[Migration(15)]
public sealed class Migration_015_ErrorsOfAnyLength : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        // From VARCHAR to TEXT, Postgres doesn't rewrite the table.
        Execute.Sql("ALTER TABLE executions ALTER COLUMN error TYPE TEXT;");
        Execute.Sql("ALTER TABLE execution_nodes ALTER COLUMN error TYPE TEXT;");
    }

    /// <inheritdoc/>
    public override void Down()
    {
        Execute.Sql("ALTER TABLE executions ALTER COLUMN error TYPE VARCHAR(4000) USING left(error, 4000);");
        Execute.Sql("ALTER TABLE execution_nodes ALTER COLUMN error TYPE VARCHAR(4000) USING left(error, 4000);");
    }
}
