// <copyright file="Migration_022_MessageConnections.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Migrations;

using FluentMigrator;

/// <summary>Adds the connections to message brokers.</summary>
[Migration(22)]
public sealed class Migration_022_MessageConnections : Migration
{
    /// <inheritdoc/>
    public override void Up() => Execute.Sql(
        """
        CREATE TABLE message_connections (
            id TEXT NOT NULL PRIMARY KEY,
            kind TEXT NOT NULL,
            settings BLOB NOT NULL,
            from_settings INTEGER NOT NULL
        );
        """);

    /// <inheritdoc/>
    public override void Down() => Delete.Table("message_connections");
}
