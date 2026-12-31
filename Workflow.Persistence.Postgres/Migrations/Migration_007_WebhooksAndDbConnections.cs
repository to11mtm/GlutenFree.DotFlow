// <copyright file="Migration_007_WebhooksAndDbConnections.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Migrations;

using FluentMigrator;

/// <summary>
/// Creates <c>webhook_registrations</c> and <c>db_connections</c>, so that every node of a cluster sees
/// the webhooks and named connections added on any of them.
/// </summary>
/// <remarks>
/// Ids are case-insensitive, like in the in-memory stores: the unique index is on <c>lower(id)</c>. There
/// is deliberately no primary key on the id itself. A second unique index would make a concurrent
/// <c>INSERT ... ON CONFLICT (lower(id))</c> fail with a duplicate-key error instead of updating.
/// </remarks>
[Migration(7)]
public sealed class Migration_007_WebhooksAndDbConnections : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        Create.Table("webhook_registrations")
            .WithColumn("webhook_id").AsCustom("TEXT").NotNullable()
            .WithColumn("workflow_def_id").AsGuid().NotNullable()
            .WithColumn("allowed_methods").AsCustom("TEXT[]").NotNullable()
            .WithColumn("secret_key").AsCustom("TEXT").Nullable()
            .WithColumn("signature_scheme").AsCustom("TEXT").Nullable()
            .WithColumn("created_at").AsCustom("TIMESTAMPTZ").NotNullable()
            .WithColumn("enabled").AsBoolean().NotNullable();
        Execute.Sql("CREATE UNIQUE INDEX ux_webhook_registrations_id ON webhook_registrations (lower(webhook_id));");

        Create.Table("db_connections")
            .WithColumn("connection_id").AsCustom("TEXT").NotNullable()
            .WithColumn("provider_key").AsCustom("TEXT").NotNullable()
            .WithColumn("connection_string_encrypted").AsCustom("TEXT").NotNullable()
            .WithColumn("display_name").AsCustom("TEXT").Nullable()
            .WithColumn("enabled").AsBoolean().NotNullable();
        Execute.Sql("CREATE UNIQUE INDEX ux_db_connections_id ON db_connections (lower(connection_id));");
    }

    /// <inheritdoc/>
    public override void Down()
    {
        Delete.Table("db_connections");
        Delete.Table("webhook_registrations");
    }
}
