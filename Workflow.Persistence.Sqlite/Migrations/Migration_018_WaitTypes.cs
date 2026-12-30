// <copyright file="Migration_018_WaitTypes.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Migrations;

using FluentMigrator;

/// <summary>
/// Adds the types of waits, who may answer them and in which ways, and to <c>run_waits</c> the wait's type and who answered.
/// </summary>
/// <remarks>Waits from before have no type. They can be answered as before.</remarks>
[Migration(18)]
public sealed class Migration_018_WaitTypes : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        Execute.Sql(
            """
            CREATE TABLE wait_types (
                id TEXT NOT NULL PRIMARY KEY,
                display_name TEXT NULL,
                from_settings INTEGER NOT NULL
            );
            """);
        Execute.Sql(
            """
            CREATE TABLE wait_type_responders (
                wait_type TEXT NOT NULL,
                kind TEXT NOT NULL,
                value TEXT NOT NULL,
                PRIMARY KEY (wait_type, kind, value)
            );
            """);
        Execute.Sql(
            """
            CREATE TABLE wait_type_ways (
                wait_type TEXT NOT NULL,
                way TEXT NOT NULL,
                PRIMARY KEY (wait_type, way)
            );
            """);
        Execute.Sql("ALTER TABLE run_waits ADD COLUMN wait_type TEXT NULL;");
        Execute.Sql("ALTER TABLE run_waits ADD COLUMN answered_by TEXT NULL;");
        Execute.Sql("CREATE INDEX ix_run_waits_type ON run_waits (wait_type) WHERE wait_type IS NOT NULL;");
    }

    /// <inheritdoc/>
    public override void Down()
    {
        Execute.Sql("DROP INDEX ix_run_waits_type;");
        Execute.Sql("ALTER TABLE run_waits DROP COLUMN answered_by;");
        Execute.Sql("ALTER TABLE run_waits DROP COLUMN wait_type;");
        Delete.Table("wait_type_ways");
        Delete.Table("wait_type_responders");
        Delete.Table("wait_types");
    }
}
