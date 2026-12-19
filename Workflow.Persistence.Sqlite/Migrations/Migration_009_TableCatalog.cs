// <copyright file="Migration_009_TableCatalog.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Migrations;

using FluentMigrator;

/// <summary>
/// Creates <c>table_catalog</c>: the table definitions imported or edited in Linq Studio, so that they
/// survive a restart. Connection ids and table names are case-insensitive.
/// </summary>
[Migration(9)]
public sealed class Migration_009_TableCatalog : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        Execute.Sql(
            """
            CREATE TABLE table_catalog (
                connection_id TEXT NOT NULL COLLATE NOCASE,
                table_name TEXT NOT NULL COLLATE NOCASE,
                schema_name TEXT NULL,
                columns TEXT NULL,
                clr_type_name TEXT NULL,
                assembly_name TEXT NULL,
                PRIMARY KEY (connection_id, table_name)
            );
            """);
    }

    /// <inheritdoc/>
    public override void Down()
    {
        Delete.Table("table_catalog");
    }
}
