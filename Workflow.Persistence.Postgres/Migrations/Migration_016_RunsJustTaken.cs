// <copyright file="Migration_016_RunsJustTaken.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Migrations;

using FluentMigrator;

/// <summary>
/// Adds <c>just_taken</c>: a server took the run after a wait and hasn't begun anything since. If it dies then, the run can go on.
/// </summary>
/// <remarks>Runs that an older version took don't have the mark, because nobody knows what they had begun.</remarks>
[Migration(16)]
public sealed class Migration_016_RunsJustTaken : Migration
{
    /// <inheritdoc/>
    public override void Up() => Execute.Sql("ALTER TABLE execution_ownership ADD COLUMN just_taken BOOLEAN NOT NULL DEFAULT FALSE;");

    /// <inheritdoc/>
    public override void Down() => Execute.Sql("ALTER TABLE execution_ownership DROP COLUMN just_taken;");
}
