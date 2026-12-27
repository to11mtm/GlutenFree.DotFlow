// <copyright file="Migration_002_TypesAndSystems.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Store.Migrations;

using FluentMigrator;

/// <summary>Task types, the systems that may ask, and the server's own keys.</summary>
[Migration(2)]
public sealed class Migration_002_TypesAndSystems : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        // The system that asked. It may only see its own tasks.
        this.Execute.Sql("ALTER TABLE tasks ADD COLUMN client text NOT NULL DEFAULT '';");

        // A version never changes. The highest one is the current one.
        this.Execute.Sql(
            """
            CREATE TABLE task_types (
                tenant text NOT NULL,
                name text NOT NULL,
                version integer NOT NULL,
                definition text NOT NULL,
                page text NOT NULL,
                parts text NOT NULL,
                fingerprint text NOT NULL,
                published_at bigint NOT NULL,
                published_by text NOT NULL,
                PRIMARY KEY (tenant, name, version)
            );
            """);

        // The key is only kept as a hash.
        this.Execute.Sql(
            """
            CREATE TABLE systems (
                key_hash text NOT NULL PRIMARY KEY,
                tenant text NOT NULL,
                name text NOT NULL,
                types text NULL,
                may_publish boolean NOT NULL,
                created_at bigint NOT NULL,
                disabled_at bigint NULL
            );
            """);
        this.Execute.Sql("CREATE UNIQUE INDEX ux_systems_name ON systems (tenant, name) WHERE disabled_at IS NULL;");

        // What the server encrypts secrets with (Data Protection), shared by all servers.
        this.Execute.Sql(
            """
            CREATE TABLE server_keys (
                name text NOT NULL PRIMARY KEY,
                xml text NOT NULL
            );
            """);
    }

    /// <inheritdoc/>
    public override void Down()
    {
        foreach (var table in new[] { "server_keys", "systems", "task_types" })
        {
            this.Delete.Table(table);
        }

        this.Execute.Sql("ALTER TABLE tasks DROP COLUMN client;");
    }
}
