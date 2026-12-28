// <copyright file="Migration_002_RunsJustTaken.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Migrations;

using FluentMigrator;

/// <summary>
/// Adds <c>just_taken</c>: a server took the run after a wait and hasn't begun anything since. If it dies then, the run can go on.
/// </summary>
/// <remarks>Runs that an older version took don't have the mark, because nobody knows what they had begun.</remarks>
[Migration(2)]
public sealed class Migration_002_RunsJustTaken : Migration
{
    /// <inheritdoc/>
    public override void Up() => Execute.Sql("ALTER TABLE execution_ownership ADD just_taken BIT NOT NULL CONSTRAINT df_execution_ownership_just_taken DEFAULT 0;");

    /// <inheritdoc/>
    public override void Down() => Execute.Sql("ALTER TABLE execution_ownership DROP CONSTRAINT df_execution_ownership_just_taken, COLUMN just_taken;");
}
