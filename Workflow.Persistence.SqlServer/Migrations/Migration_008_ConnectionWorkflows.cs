// <copyright file="Migration_008_ConnectionWorkflows.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Migrations;

using FluentMigrator;

/// <summary>Adds to connections which workflows may ask through them. Those from before are for all.</summary>
[Migration(8)]
public sealed class Migration_008_ConnectionWorkflows : Migration
{
    /// <inheritdoc/>
    public override void Up() => Execute.Sql("ALTER TABLE message_connections ADD workflows NVARCHAR(MAX) COLLATE Latin1_General_100_BIN2 NULL;");

    /// <inheritdoc/>
    public override void Down() => Execute.Sql("ALTER TABLE message_connections DROP COLUMN workflows;");
}
