// <copyright file="Migration_016_CaseInsensitiveIds.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Migrations;

using FluentMigrator;

/// <summary>
/// Makes the ids of webhooks and database connections case-insensitive, as they are in Postgres. SQLite
/// can't change a column's collation, so both tables are built again.
/// </summary>
/// <remarks>
/// Before, <c>Ab</c> and <c>ab</c> could both be stored. All such rows are kept, unchanged: the first has
/// <c>case_twin</c> 0 and the others 1, 2, and so on. The key makes sure that no new id gets a twin.
/// </remarks>
[Migration(16)]
public sealed class Migration_016_CaseInsensitiveIds : Migration
{
    private const string WebhookColumns = "workflow_def_id, allowed_methods, secret_key, signature_scheme, created_at, enabled";

    private const string WebhookColumnTypes =
        """
        workflow_def_id TEXT NOT NULL,
        allowed_methods TEXT NOT NULL,
        secret_key TEXT NULL,
        signature_scheme TEXT NULL,
        created_at TEXT NOT NULL,
        enabled INTEGER NOT NULL DEFAULT 1
        """;

    private const string ConnectionColumns = "provider_key, connection_string_encrypted, display_name, enabled";

    private const string ConnectionColumnTypes =
        """
        provider_key TEXT NOT NULL,
        connection_string_encrypted TEXT NOT NULL,
        display_name TEXT NULL,
        enabled INTEGER NOT NULL DEFAULT 1
        """;

    /// <inheritdoc/>
    public override void Up()
    {
        IgnoreCase("webhook_registrations", "webhook_id", WebhookColumns, WebhookColumnTypes);
        IgnoreCase("db_connections", "connection_id", ConnectionColumns, ConnectionColumnTypes);
    }

    /// <inheritdoc/>
    public override void Down()
    {
        RespectCase("webhook_registrations", "webhook_id", WebhookColumns, WebhookColumnTypes);
        RespectCase("db_connections", "connection_id", ConnectionColumns, ConnectionColumnTypes);
    }

    private void IgnoreCase(string table, string id, string columns, string columnTypes)
    {
        Execute.Sql($"ALTER TABLE {table} RENAME TO {table}_old;");
        Execute.Sql(
            $"""
            CREATE TABLE {table} (
                {id} TEXT NOT NULL COLLATE NOCASE,
                case_twin INTEGER NOT NULL DEFAULT 0,
                {columnTypes},
                PRIMARY KEY ({id}, case_twin)
            );
            """);
        Execute.Sql(
            $"""
            INSERT INTO {table} ({id}, case_twin, {columns})
            SELECT {id}, ROW_NUMBER() OVER (PARTITION BY {id} COLLATE NOCASE ORDER BY rowid) - 1, {columns}
            FROM {table}_old ORDER BY rowid;
            """);
        Execute.Sql($"DROP TABLE {table}_old;");
    }

    private void RespectCase(string table, string id, string columns, string columnTypes)
    {
        Execute.Sql($"ALTER TABLE {table} RENAME TO {table}_old;");
        Execute.Sql(
            $"""
            CREATE TABLE {table} (
                {id} TEXT NOT NULL,
                {columnTypes},
                CONSTRAINT pk_{table} PRIMARY KEY ({id})
            );
            """);
        Execute.Sql($"INSERT INTO {table} ({id}, {columns}) SELECT {id}, {columns} FROM {table}_old ORDER BY rowid;");
        Execute.Sql($"DROP TABLE {table}_old;");
    }
}
