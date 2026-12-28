// <copyright file="Migration_001_Tasks.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Store.Migrations;

using FluentMigrator;

/// <summary>
/// The tables of the task service. The SQL is what Postgres and SQLite both understand, so there is one set of migrations: times are Unix
/// milliseconds, ids and JSON are text.
/// </summary>
[Migration(1)]
public sealed class Migration_001_Tasks : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        // The truth. Everything about a task can be made again from here, except for what the caller sent.
        this.Execute.Sql(
            """
            CREATE TABLE task_events (
                task text NOT NULL,
                version integer NOT NULL,
                name text NOT NULL,
                at bigint NOT NULL,
                json text NOT NULL,
                hash text NULL,
                PRIMARY KEY (task, version)
            );
            """);

        // What lists, searches and workers need, so that they never have to read events.
        this.Execute.Sql(
            """
            CREATE TABLE tasks (
                id text NOT NULL PRIMARY KEY,
                tenant text NOT NULL,
                type text NOT NULL,
                type_version integer NOT NULL,
                subject text NULL,
                sort_order bigint NULL,
                status integer NOT NULL,
                version integer NOT NULL,
                agreed boolean NOT NULL,
                work_finished boolean NOT NULL,
                stuck boolean NOT NULL,
                asker_provider text NULL,
                asker_id text NULL,
                not_the_asker boolean NOT NULL,
                title text NOT NULL,
                summary text NOT NULL,
                created_at bigint NOT NULL,
                due_at bigint NULL,
                next_at bigint NULL
            );
            """);
        this.Execute.Sql("CREATE INDEX ix_tasks_subject ON tasks (tenant, type, subject, sort_order) WHERE subject IS NOT NULL;");
        this.Execute.Sql("CREATE INDEX ix_tasks_next ON tasks (next_at) WHERE next_at IS NOT NULL;");
        this.Execute.Sql("CREATE INDEX ix_tasks_asker ON tasks (tenant, asker_provider, asker_id, id) WHERE asker_id IS NOT NULL;");
        this.Execute.Sql("CREATE INDEX ix_tasks_stuck ON tasks (tenant, id) WHERE stuck;");

        // Large, and only needed for one task at a time.
        this.Execute.Sql(
            """
            CREATE TABLE task_content (
                task text NOT NULL PRIMARY KEY,
                content text NOT NULL,
                answer_to text NULL,
                correlation_id text NULL
            );
            """);

        // role: see TaskPersonRow.
        this.Execute.Sql(
            """
            CREATE TABLE task_people (
                task text NOT NULL,
                role integer NOT NULL,
                provider text NOT NULL,
                id text NOT NULL,
                PRIMARY KEY (task, role, provider, id)
            );
            """);
        this.Execute.Sql("CREATE INDEX ix_task_people_who ON task_people (id, provider, role, task);");

        this.Execute.Sql(
            """
            CREATE TABLE task_keys (
                tenant text NOT NULL,
                client text NOT NULL,
                key text NOT NULL,
                task text NOT NULL,
                fingerprint text NOT NULL,
                PRIMARY KEY (tenant, client, key)
            );
            """);

        // One row for each subject, only to lock it.
        this.Execute.Sql(
            """
            CREATE TABLE subjects (
                tenant text NOT NULL,
                type text NOT NULL,
                subject text NOT NULL,
                touched_at bigint NOT NULL,
                PRIMARY KEY (tenant, type, subject)
            );
            """);

        this.Execute.Sql(
            """
            CREATE TABLE outbox (
                id text NOT NULL PRIMARY KEY,
                tenant text NOT NULL,
                task text NOT NULL,
                kind text NOT NULL,
                json text NOT NULL,
                created_at bigint NOT NULL,
                next_at bigint NULL,
                attempts integer NOT NULL,
                last_error text NULL
            );
            """);
        this.Execute.Sql("CREATE INDEX ix_outbox_next ON outbox (kind, next_at) WHERE next_at IS NOT NULL;");
        this.Execute.Sql("CREATE INDEX ix_outbox_task ON outbox (task);");
    }

    /// <inheritdoc/>
    public override void Down()
    {
        foreach (var table in new[] { "outbox", "subjects", "task_keys", "task_people", "task_content", "tasks", "task_events" })
        {
            this.Delete.Table(table);
        }
    }
}
