// <copyright file="Migration_004_SignIn.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Store.Migrations;

using FluentMigrator;

/// <summary>What signing in needs: accounts, sessions, invitations, who stands in for whom, and what was changed about people.</summary>
[Migration(4)]
public sealed class Migration_004_SignIn : Migration
{
    private static readonly string[] Tables = ["people_log", "absences", "invitations", "sessions", "accounts"];

    /// <inheritdoc/>
    public override void Up()
    {
        this.Execute.Sql("ALTER TABLE people ADD COLUMN switched_off_at bigint NULL;");
        this.Execute.Sql("ALTER TABLE people ADD COLUMN erased_at bigint NULL;");

        // given: by an administrator, so a sign-in doesn't take it away. All there were until now are.
        this.Execute.Sql(
            """
            CREATE TABLE person_groups_new (
                tenant text NOT NULL,
                provider text NOT NULL,
                id text NOT NULL,
                group_provider text NOT NULL,
                group_id text NOT NULL,
                given boolean NOT NULL,
                PRIMARY KEY (tenant, provider, id, group_provider, group_id, given)
            );
            """);
        this.Execute.Sql("INSERT INTO person_groups_new SELECT tenant, provider, id, group_provider, group_id, TRUE FROM person_groups;");
        this.Execute.Sql("DROP TABLE person_groups;");
        this.Execute.Sql("ALTER TABLE person_groups_new RENAME TO person_groups;");
        this.Execute.Sql("CREATE INDEX ix_person_groups_group ON person_groups (tenant, group_provider, group_id);");
        this.Execute.Sql(
            """
            CREATE TABLE accounts (
                tenant text NOT NULL,
                id text NOT NULL,
                password text NOT NULL,
                failed int NOT NULL,
                locked_until bigint NULL,
                changed_at bigint NOT NULL,
                PRIMARY KEY (tenant, id)
            );
            """);
        this.Execute.Sql(
            """
            CREATE TABLE sessions (
                hash text NOT NULL PRIMARY KEY,
                tenant text NOT NULL,
                provider text NOT NULL,
                id text NOT NULL,
                way text NOT NULL,
                verified boolean NOT NULL,
                created_at bigint NOT NULL,
                ends_at bigint NOT NULL
            );
            """);
        this.Execute.Sql("CREATE INDEX ix_sessions_person ON sessions (tenant, provider, id);");
        this.Execute.Sql("CREATE INDEX ix_sessions_ends ON sessions (ends_at);");
        this.Execute.Sql("CREATE TABLE invitations (hash text NOT NULL PRIMARY KEY, tenant text NOT NULL, id text NULL, ends_at bigint NOT NULL);");
        this.Execute.Sql(
            """
            CREATE TABLE absences (
                tenant text NOT NULL,
                provider text NOT NULL,
                id text NOT NULL,
                deputy_provider text NOT NULL,
                deputy_id text NOT NULL,
                from_at bigint NOT NULL,
                until_at bigint NOT NULL,
                PRIMARY KEY (tenant, provider, id)
            );
            """);
        this.Execute.Sql("CREATE INDEX ix_absences_deputy ON absences (tenant, deputy_provider, deputy_id);");
        this.Execute.Sql(
            """
            CREATE TABLE people_log (
                id text NOT NULL PRIMARY KEY,
                tenant text NOT NULL,
                at bigint NOT NULL,
                by_whom text NOT NULL,
                what text NOT NULL,
                person text NOT NULL,
                detail text NOT NULL
            );
            """);
        this.Execute.Sql("CREATE INDEX ix_people_log ON people_log (tenant, id);");
    }

    /// <inheritdoc/>
    public override void Down()
    {
        foreach (var table in Tables)
        {
            this.Delete.Table(table);
        }

        this.Execute.Sql("CREATE TABLE person_groups_old (tenant text NOT NULL, provider text NOT NULL, id text NOT NULL, group_provider text NOT NULL, group_id text NOT NULL, PRIMARY KEY (tenant, provider, id, group_provider, group_id));");
        this.Execute.Sql("INSERT INTO person_groups_old SELECT DISTINCT tenant, provider, id, group_provider, group_id FROM person_groups;");
        this.Execute.Sql("DROP TABLE person_groups;");
        this.Execute.Sql("ALTER TABLE person_groups_old RENAME TO person_groups;");
        this.Execute.Sql("CREATE INDEX ix_person_groups_group ON person_groups (tenant, group_provider, group_id);");
        this.Execute.Sql("ALTER TABLE people DROP COLUMN erased_at;");
        this.Execute.Sql("ALTER TABLE people DROP COLUMN switched_off_at;");
    }
}
