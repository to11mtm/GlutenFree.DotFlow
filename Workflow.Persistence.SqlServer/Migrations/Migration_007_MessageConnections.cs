// <copyright file="Migration_007_MessageConnections.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Migrations;

using FluentMigrator;

/// <summary>Adds the connections to message brokers.</summary>
[Migration(7)]
public sealed class Migration_007_MessageConnections : Migration
{
    /// <inheritdoc/>
    public override void Up() => Execute.Sql(
        """
        CREATE TABLE message_connections (
            id NVARCHAR(200) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT pk_message_connections PRIMARY KEY,
            kind NVARCHAR(50) COLLATE Latin1_General_100_BIN2 NOT NULL,
            settings VARBINARY(MAX) NOT NULL,
            from_settings BIT NOT NULL
        );
        """);

    /// <inheritdoc/>
    public override void Down() => Delete.Table("message_connections");
}
