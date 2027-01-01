// <copyright file="Migration_021_MessageConnections.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Migrations;

using FluentMigrator;

/// <summary>Adds the connections to message brokers.</summary>
[Migration(21)]
public sealed class Migration_021_MessageConnections : Migration
{
    /// <inheritdoc/>
    public override void Up() => Execute.Sql(
        """
        CREATE TABLE message_connections (
            id TEXT NOT NULL PRIMARY KEY,
            kind TEXT NOT NULL,
            settings BYTEA NOT NULL,
            from_settings BOOLEAN NOT NULL
        );
        """);

    /// <inheritdoc/>
    public override void Down() => Delete.Table("message_connections");
}
