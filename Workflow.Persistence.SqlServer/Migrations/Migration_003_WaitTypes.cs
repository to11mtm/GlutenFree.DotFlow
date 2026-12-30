// <copyright file="Migration_003_WaitTypes.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Migrations;

using FluentMigrator;

/// <summary>
/// Adds the types of waits, who may answer them and in which ways, and to <c>run_waits</c> the wait's type and who answered.
/// </summary>
/// <remarks>Waits from before have no type. They can be answered as before.</remarks>
[Migration(3)]
public sealed class Migration_003_WaitTypes : Migration
{
    private const string Exact = "COLLATE Latin1_General_100_BIN2";

    /// <inheritdoc/>
    public override void Up()
    {
        Execute.Sql(
            $"""
            CREATE TABLE wait_types (
                id NVARCHAR(200) {Exact} NOT NULL CONSTRAINT pk_wait_types PRIMARY KEY,
                display_name NVARCHAR(200) {Exact} NULL,
                from_settings BIT NOT NULL
            );
            """);
        Execute.Sql(
            $"""
            CREATE TABLE wait_type_responders (
                wait_type NVARCHAR(200) {Exact} NOT NULL,
                kind NVARCHAR(20) {Exact} NOT NULL,
                value NVARCHAR(200) {Exact} NOT NULL,
                CONSTRAINT pk_wait_type_responders PRIMARY KEY (wait_type, kind, value)
            );
            """);
        Execute.Sql(
            $"""
            CREATE TABLE wait_type_ways (
                wait_type NVARCHAR(200) {Exact} NOT NULL,
                way NVARCHAR(200) {Exact} NOT NULL,
                CONSTRAINT pk_wait_type_ways PRIMARY KEY (wait_type, way)
            );
            """);
        Execute.Sql($"ALTER TABLE run_waits ADD wait_type NVARCHAR(200) {Exact} NULL, answered_by NVARCHAR(MAX) {Exact} NULL;");
        Execute.Sql("CREATE INDEX ix_run_waits_type ON run_waits (wait_type) WHERE wait_type IS NOT NULL;");
    }

    /// <inheritdoc/>
    public override void Down()
    {
        Execute.Sql("DROP INDEX ix_run_waits_type ON run_waits;");
        Execute.Sql("ALTER TABLE run_waits DROP COLUMN answered_by, COLUMN wait_type;");
        Delete.Table("wait_type_ways");
        Delete.Table("wait_type_responders");
        Delete.Table("wait_types");
    }
}
