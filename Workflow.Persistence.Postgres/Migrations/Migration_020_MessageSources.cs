// <copyright file="Migration_020_MessageSources.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Migrations;

using FluentMigrator;

/// <summary>
/// Adds the sources of messages and the last messages of each, to workflows the source that starts them, and to types of waits how
/// messages answer them.
/// </summary>
/// <remarks>Workflows from before have no step that receives messages, so their column stays empty.</remarks>
[Migration(20)]
public sealed class Migration_020_MessageSources : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        Execute.Sql(
            """
            CREATE TABLE message_sources (
                id TEXT NOT NULL PRIMARY KEY,
                kind TEXT NOT NULL,
                settings BYTEA NOT NULL,
                enabled BOOLEAN NOT NULL,
                workflows TEXT NULL,
                from_settings BOOLEAN NOT NULL
            );
            """);
        Execute.Sql(
            """
            CREATE TABLE source_messages (
                id UUID NOT NULL PRIMARY KEY,
                source TEXT NOT NULL,
                message_id TEXT NULL,
                received_at TIMESTAMPTZ NOT NULL,
                outcome TEXT NOT NULL,
                detail TEXT NULL,
                message BYTEA NOT NULL
            );
            """);
        Execute.Sql("CREATE INDEX ix_source_messages_source ON source_messages (source, received_at);");
        Execute.Sql("ALTER TABLE workflows ADD COLUMN message_source TEXT NULL;");
        Execute.Sql("CREATE INDEX ix_workflows_message_source ON workflows (message_source) WHERE message_source IS NOT NULL;");
        Execute.Sql("ALTER TABLE wait_types ADD COLUMN answers TEXT NULL;");
    }

    /// <inheritdoc/>
    public override void Down()
    {
        Execute.Sql("ALTER TABLE wait_types DROP COLUMN answers;");
        Execute.Sql("DROP INDEX ix_workflows_message_source;");
        Execute.Sql("ALTER TABLE workflows DROP COLUMN message_source;");
        Delete.Table("source_messages");
        Delete.Table("message_sources");
    }
}
