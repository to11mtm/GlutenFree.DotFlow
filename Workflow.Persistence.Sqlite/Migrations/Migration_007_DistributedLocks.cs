// <copyright file="Migration_007_DistributedLocks.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Migrations;

using FluentMigrator;

/// <summary>
/// Phase 4.4.5 — creates <c>distributed_locks</c>: one row per lock name, never deleted so the
/// fencing token keeps counting up. <c>expires_at</c> is Unix milliseconds on the database clock.
/// </summary>
[Migration(7)]
public sealed class Migration_007_DistributedLocks : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        Create.Table("distributed_locks")
            .WithColumn("name").AsString().NotNullable().PrimaryKey("pk_distributed_locks")
            .WithColumn("owner_id").AsString().NotNullable()
            .WithColumn("fencing_token").AsInt64().NotNullable()
            .WithColumn("expires_at").AsInt64().NotNullable();
    }

    /// <inheritdoc/>
    public override void Down()
    {
        Delete.Table("distributed_locks");
    }
}
