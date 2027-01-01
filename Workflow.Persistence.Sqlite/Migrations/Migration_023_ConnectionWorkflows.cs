// <copyright file="Migration_023_ConnectionWorkflows.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Migrations;

using FluentMigrator;

/// <summary>Adds to connections which workflows may ask through them. Those from before are for all.</summary>
[Migration(23)]
public sealed class Migration_023_ConnectionWorkflows : Migration
{
    /// <inheritdoc/>
    public override void Up() => Execute.Sql("ALTER TABLE message_connections ADD COLUMN workflows TEXT NULL;");

    /// <inheritdoc/>
    public override void Down() => Execute.Sql("ALTER TABLE message_connections DROP COLUMN workflows;");
}
