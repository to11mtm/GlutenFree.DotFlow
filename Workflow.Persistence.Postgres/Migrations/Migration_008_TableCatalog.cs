// <copyright file="Migration_008_TableCatalog.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Migrations;

using FluentMigrator;

/// <summary>
/// Creates <c>table_catalog</c>: the table definitions imported or edited in Linq Studio, so that every
/// node of a cluster sees them.
/// </summary>
/// <remarks>
/// Keyed on connection id and table name, both case-insensitive, through one unique index and no primary
/// key (see <see cref="Migration_007_WebhooksAndDbConnections"/>). There is no foreign key to
/// <c>db_connections</c>: tables can be defined for a connection that isn't saved yet.
/// </remarks>
[Migration(8)]
public sealed class Migration_008_TableCatalog : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        Create.Table("table_catalog")
            .WithColumn("connection_id").AsCustom("TEXT").NotNullable()
            .WithColumn("table_name").AsCustom("TEXT").NotNullable()
            .WithColumn("schema_name").AsCustom("TEXT").Nullable()
            .WithColumn("columns").AsCustom("JSONB").Nullable()
            .WithColumn("clr_type_name").AsCustom("TEXT").Nullable()
            .WithColumn("assembly_name").AsCustom("TEXT").Nullable();
        Execute.Sql("CREATE UNIQUE INDEX ux_table_catalog_key ON table_catalog (lower(connection_id), lower(table_name));");
    }

    /// <inheritdoc/>
    public override void Down()
    {
        Delete.Table("table_catalog");
    }
}
