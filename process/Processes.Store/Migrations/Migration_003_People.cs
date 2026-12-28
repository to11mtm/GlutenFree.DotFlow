// <copyright file="Migration_003_People.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Store.Migrations;

using FluentMigrator;

/// <summary>
/// People with their names and addresses. Events only have references to them, so a person can be erased here and the history stays whole.
/// </summary>
[Migration(3)]
public sealed class Migration_003_People : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        this.Execute.Sql(
            """
            CREATE TABLE people (
                tenant text NOT NULL,
                provider text NOT NULL,
                id text NOT NULL,
                name text NOT NULL,
                email text NULL,
                changed_at bigint NOT NULL,
                PRIMARY KEY (tenant, provider, id)
            );
            """);
        this.Execute.Sql(
            """
            CREATE TABLE person_groups (
                tenant text NOT NULL,
                provider text NOT NULL,
                id text NOT NULL,
                group_provider text NOT NULL,
                group_id text NOT NULL,
                PRIMARY KEY (tenant, provider, id, group_provider, group_id)
            );
            """);
        this.Execute.Sql("CREATE INDEX ix_person_groups_group ON person_groups (tenant, group_provider, group_id);");
    }

    /// <inheritdoc/>
    public override void Down()
    {
        this.Delete.Table("person_groups");
        this.Delete.Table("people");
    }
}
