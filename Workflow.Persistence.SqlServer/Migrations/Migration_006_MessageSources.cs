// <copyright file="Migration_006_MessageSources.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Migrations;

using FluentMigrator;

/// <summary>
/// Adds the sources of messages and the last messages of each, to workflows the source that starts them, and to types of waits how
/// messages answer them.
/// </summary>
/// <remarks>Workflows from before have no step that receives messages, so their column stays empty.</remarks>
[Migration(6)]
public sealed class Migration_006_MessageSources : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        Execute.Sql(
            """
            CREATE TABLE message_sources (
                id NVARCHAR(200) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT pk_message_sources PRIMARY KEY,
                kind NVARCHAR(50) COLLATE Latin1_General_100_BIN2 NOT NULL,
                settings VARBINARY(MAX) NOT NULL,
                enabled BIT NOT NULL,
                workflows NVARCHAR(MAX) COLLATE Latin1_General_100_BIN2 NULL,
                from_settings BIT NOT NULL
            );
            """);
        Execute.Sql(
            """
            CREATE TABLE source_messages (
                id UNIQUEIDENTIFIER NOT NULL CONSTRAINT pk_source_messages PRIMARY KEY,
                source NVARCHAR(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
                message_id NVARCHAR(400) COLLATE Latin1_General_100_BIN2 NULL,
                received_at DATETIMEOFFSET(7) NOT NULL,
                outcome NVARCHAR(50) COLLATE Latin1_General_100_BIN2 NOT NULL,
                detail NVARCHAR(MAX) COLLATE Latin1_General_100_BIN2 NULL,
                message VARBINARY(MAX) NOT NULL
            );
            """);
        Execute.Sql("CREATE INDEX ix_source_messages_source ON source_messages (source, received_at);");
        Execute.Sql("ALTER TABLE workflows ADD message_source NVARCHAR(200) COLLATE Latin1_General_100_BIN2 NULL;");
        Execute.Sql("CREATE INDEX ix_workflows_message_source ON workflows (message_source) WHERE message_source IS NOT NULL;");
        Execute.Sql("ALTER TABLE wait_types ADD answers NVARCHAR(MAX) COLLATE Latin1_General_100_BIN2 NULL;");
    }

    /// <inheritdoc/>
    public override void Down()
    {
        Execute.Sql("ALTER TABLE wait_types DROP COLUMN answers;");
        Execute.Sql("DROP INDEX ix_workflows_message_source ON workflows;");
        Execute.Sql("ALTER TABLE workflows DROP COLUMN message_source;");
        Delete.Table("source_messages");
        Delete.Table("message_sources");
    }
}
