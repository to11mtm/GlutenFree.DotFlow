// <copyright file="Migration_001_InitialSchema.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Migrations;

using FluentMigrator;

/// <summary>
/// All tables. They match the Postgres ones after its migration 15; there was no SQL Server database before, so nothing had to be upgraded.
/// </summary>
/// <remarks>
/// <para>Every text column names its collation, so that nothing depends on the server's. That is usually one that ignores case, and takes any
/// emoji for any other.</para>
/// <para>A clustered key can have 900 bytes and another index 1,700, so texts in them have a length. A text that is too long is refused. Keys
/// that a <c>MERGE</c> uses have to be clustered, see <c>MergeHint</c>.</para>
/// <para>Node records are in the order of their runs. In the order of their numbers, all writers would add to the same last page and wait for each other.</para>
/// <para>Most JSON is text, on every server. The server's own <c>json</c> type changes what it stores: <c>1.5e-12</c> becomes 0, numbers above 1e38
/// are refused, and so is a value that isn't an object or an array. It is only used for lists of names that this program makes itself.</para>
/// </remarks>
[Migration(1)]
public sealed class Migration_001_InitialSchema : Migration
{
    private const string Exact = "COLLATE Latin1_General_100_BIN2";

    private readonly string json;

    /// <summary>Initializes a new instance of the <see cref="Migration_001_InitialSchema"/> class.</summary>
    /// <param name="json">The type for JSON.</param>
    public Migration_001_InitialSchema(JsonColumnType json) => this.json = json.Sql;

    /// <inheritdoc/>
    public override void Up()
    {
        Execute.Sql(
            $"""
            CREATE TABLE workflows (
                id UNIQUEIDENTIFIER NOT NULL CONSTRAINT pk_workflows PRIMARY KEY,
                name NVARCHAR(500) {Exact} NOT NULL,
                description NVARCHAR(2000) {Exact} NULL,
                definition NVARCHAR(MAX) {Exact} NOT NULL,
                version NVARCHAR(50) {Exact} NOT NULL,
                is_active BIT NOT NULL,
                created_at DATETIMEOFFSET(7) NOT NULL,
                updated_at DATETIMEOFFSET(7) NOT NULL,
                tags {json} NULL,
                metadata NVARCHAR(MAX) {Exact} NULL,
                revision INT NOT NULL,
                INDEX ix_workflows_name (name),
                INDEX ix_workflows_created_at (created_at)
            );
            """);
        Execute.Sql(
            $"""
            CREATE TABLE workflow_revisions (
                workflow_id UNIQUEIDENTIFIER NOT NULL,
                revision INT NOT NULL,
                definition NVARCHAR(MAX) {Exact} NOT NULL,
                version_label NVARCHAR(50) {Exact} NOT NULL,
                saved_at DATETIMEOFFSET(7) NOT NULL,
                saved_by NVARCHAR(MAX) {Exact} NULL,
                CONSTRAINT pk_workflow_revisions PRIMARY KEY (workflow_id, revision)
            );
            """);
        Execute.Sql(
            $"""
            CREATE TABLE executions (
                id UNIQUEIDENTIFIER NOT NULL CONSTRAINT pk_executions PRIMARY KEY,
                workflow_id UNIQUEIDENTIFIER NOT NULL,
                state NVARCHAR(50) {Exact} NOT NULL,
                started_at DATETIMEOFFSET(7) NOT NULL,
                completed_at DATETIMEOFFSET(7) NULL,
                inputs NVARCHAR(MAX) {Exact} NULL,
                outputs NVARCHAR(MAX) {Exact} NULL,
                error NVARCHAR(MAX) {Exact} NULL,
                triggered_by NVARCHAR(500) {Exact} NULL,
                workflow_revision INT NULL,
                begin_token UNIQUEIDENTIFIER NULL,
                request_caller NVARCHAR(450) {Exact} NULL,
                request_key NVARCHAR(400) {Exact} NULL,
                request_salt NVARCHAR(MAX) {Exact} NULL,
                request_hash NVARCHAR(MAX) {Exact} NULL,
                correlation_id NVARCHAR(400) {Exact} NULL,
                on_behalf_of NVARCHAR(MAX) {Exact} NULL,
                callback_endpoint NVARCHAR(400) {Exact} NULL,
                INDEX ix_executions_workflow (workflow_id),
                INDEX ix_executions_state (state, started_at),
                INDEX ix_executions_started_at (started_at),
                INDEX ix_executions_correlation (correlation_id) WHERE correlation_id IS NOT NULL,
                INDEX ux_executions_request UNIQUE (request_caller, request_key) WHERE request_key IS NOT NULL
            );
            """);
        Execute.Sql(
            $"""
            CREATE TABLE execution_nodes (
                id BIGINT IDENTITY NOT NULL,
                execution_id UNIQUEIDENTIFIER NOT NULL,
                node_id NVARCHAR(440) {Exact} NOT NULL,
                state NVARCHAR(50) {Exact} NOT NULL,
                started_at DATETIMEOFFSET(7) NOT NULL,
                completed_at DATETIMEOFFSET(7) NULL,
                inputs NVARCHAR(MAX) {Exact} NULL,
                outputs NVARCHAR(MAX) {Exact} NULL,
                error NVARCHAR(MAX) {Exact} NULL,
                duration_ms BIGINT NULL,
                loop_id NVARCHAR(MAX) {Exact} NULL,
                loop_iteration INT NULL,
                sub_graph_id NVARCHAR(MAX) {Exact} NULL,
                metadata NVARCHAR(MAX) {Exact} NULL,
                CONSTRAINT pk_execution_nodes PRIMARY KEY (execution_id, id)
            );
            """);
        Execute.Sql(
            $"""
            CREATE TABLE execution_ownership (
                execution_id UNIQUEIDENTIFIER NOT NULL CONSTRAINT pk_execution_ownership PRIMARY KEY,
                workflow_id UNIQUEIDENTIFIER NOT NULL,
                owner NVARCHAR(500) {Exact} NOT NULL,
                resumable BIT NOT NULL,
                sequence BIGINT NOT NULL DEFAULT 0,
                [checkpoint] VARBINARY(MAX) NULL,
                updated_at DATETIMEOFFSET(7) NOT NULL DEFAULT TODATETIMEOFFSET(SYSUTCDATETIME(), 0)
            );
            """);
        Execute.Sql(
            $"""
            CREATE TABLE run_waits (
                execution_id UNIQUEIDENTIFIER NOT NULL,
                node_id NVARCHAR(440) {Exact} NOT NULL,
                [open] BIT NOT NULL,
                since DATETIMEOFFSET(7) NULL,
                deadline DATETIMEOFFSET(7) NULL,
                answered_at DATETIMEOFFSET(7) NULL,
                payload VARBINARY(MAX) NULL,
                timed_out_at DATETIMEOFFSET(7) NULL,
                CONSTRAINT pk_run_waits PRIMARY KEY (execution_id, node_id),
                INDEX ix_run_waits_deadline (deadline) WHERE [open] = 1,
                INDEX ix_run_waits_answered (answered_at) WHERE [open] = 1 AND answered_at IS NOT NULL
            );
            """);
        Execute.Sql(
            $"""
            CREATE TABLE completion_notices (
                id UNIQUEIDENTIFIER NOT NULL CONSTRAINT pk_completion_notices PRIMARY KEY,
                execution_id UNIQUEIDENTIFIER NOT NULL CONSTRAINT ux_completion_notices_execution UNIQUE,
                endpoint NVARCHAR(400) {Exact} NOT NULL,
                payload NVARCHAR(MAX) {Exact} NOT NULL,
                state NVARCHAR(50) {Exact} NOT NULL,
                created_at DATETIMEOFFSET(7) NOT NULL,
                since DATETIMEOFFSET(7) NOT NULL,
                attempts INT NOT NULL,
                next_attempt_at DATETIMEOFFSET(7) NOT NULL,
                last_error NVARCHAR(MAX) {Exact} NULL,
                delivered_at DATETIMEOFFSET(7) NULL,
                lease UNIQUEIDENTIFIER NULL,
                INDEX ix_completion_notices_due (endpoint, next_attempt_at) WHERE state = N'Waiting',
                INDEX ix_completion_notices_state (state, created_at)
            );
            """);
        Execute.Sql(
            $"""
            CREATE TABLE variables (
                id BIGINT IDENTITY NOT NULL CONSTRAINT pk_variables PRIMARY KEY,
                scope_kind NVARCHAR(50) {Exact} NOT NULL,
                scope_id UNIQUEIDENTIFIER NULL,
                name NVARCHAR(500) {Exact} NOT NULL,
                value NVARCHAR(MAX) {Exact} NULL,
                value_type NVARCHAR(500) {Exact} NOT NULL,
                version INT NOT NULL,
                created_at DATETIMEOFFSET(7) NOT NULL,
                updated_at DATETIMEOFFSET(7) NOT NULL,
                CONSTRAINT ux_variables_scope_name_version UNIQUE (scope_kind, scope_id, name, version)
            );
            """);
        Execute.Sql(
            $"""
            CREATE TABLE audit_log (
                id BIGINT IDENTITY NOT NULL CONSTRAINT pk_audit_log PRIMARY KEY,
                at DATETIMEOFFSET(7) NOT NULL,
                actor NVARCHAR(MAX) {Exact} NULL,
                actor_verified BIT NOT NULL,
                action NVARCHAR(200) {Exact} NOT NULL,
                target_type NVARCHAR(100) {Exact} NOT NULL,
                target_id UNIQUEIDENTIFIER NOT NULL,
                workflow_revision INT NULL,
                correlation_id NVARCHAR(400) {Exact} NULL,
                details NVARCHAR(MAX) {Exact} NOT NULL,
                INDEX ix_audit_log_target (target_type, target_id),
                INDEX ix_audit_log_at (at)
            );
            """);
        Execute.Sql(
            $"""
            CREATE TABLE blobs (
                [key] NVARCHAR(450) {Exact} NOT NULL CONSTRAINT pk_blobs PRIMARY KEY,
                data VARBINARY(MAX) NOT NULL,
                content_type NVARCHAR(500) {Exact} NULL,
                etag NVARCHAR(100) {Exact} NOT NULL,
                byte_size BIGINT NOT NULL,
                created_at DATETIMEOFFSET(7) NOT NULL,
                updated_at DATETIMEOFFSET(7) NOT NULL
            );
            """);
        Execute.Sql(
            $"""
            CREATE TABLE distributed_locks (
                name NVARCHAR(450) {Exact} NOT NULL CONSTRAINT pk_distributed_locks PRIMARY KEY,
                owner_id NVARCHAR(100) {Exact} NOT NULL,
                fencing_token BIGINT NOT NULL,
                expires_at DATETIMEOFFSET(7) NOT NULL
            );
            """);
        Execute.Sql(
            $"""
            CREATE TABLE webhook_registrations (
                webhook_key NVARCHAR(450) {Exact} NOT NULL CONSTRAINT pk_webhook_registrations PRIMARY KEY,
                webhook_id NVARCHAR(450) {Exact} NOT NULL,
                workflow_def_id UNIQUEIDENTIFIER NOT NULL,
                allowed_methods {json} NOT NULL,
                secret_key NVARCHAR(MAX) {Exact} NULL,
                signature_scheme NVARCHAR(MAX) {Exact} NULL,
                created_at DATETIMEOFFSET(7) NOT NULL,
                enabled BIT NOT NULL
            );
            """);
        Execute.Sql(
            $"""
            CREATE TABLE db_connections (
                connection_key NVARCHAR(225) {Exact} NOT NULL CONSTRAINT pk_db_connections PRIMARY KEY,
                connection_id NVARCHAR(225) {Exact} NOT NULL,
                provider_key NVARCHAR(100) {Exact} NOT NULL,
                connection_string_encrypted NVARCHAR(MAX) {Exact} NOT NULL,
                display_name NVARCHAR(MAX) {Exact} NULL,
                enabled BIT NOT NULL
            );
            """);
        Execute.Sql(
            $"""
            CREATE TABLE table_catalog (
                connection_key NVARCHAR(225) {Exact} NOT NULL,
                table_key NVARCHAR(225) {Exact} NOT NULL,
                connection_id NVARCHAR(225) {Exact} NOT NULL,
                table_name NVARCHAR(225) {Exact} NOT NULL,
                schema_name NVARCHAR(MAX) {Exact} NULL,
                columns {json} NULL,
                clr_type_name NVARCHAR(MAX) {Exact} NULL,
                assembly_name NVARCHAR(MAX) {Exact} NULL,
                CONSTRAINT pk_table_catalog PRIMARY KEY (connection_key, table_key)
            );
            """);
    }

    /// <inheritdoc/>
    public override void Down()
    {
        foreach (var table in new[]
        {
            "workflows",
            "workflow_revisions",
            "executions",
            "execution_nodes",
            "execution_ownership",
            "run_waits",
            "completion_notices",
            "variables",
            "audit_log",
            "blobs",
            "distributed_locks",
            "webhook_registrations",
            "db_connections",
            "table_catalog",
        })
        {
            Delete.Table(table);
        }
    }
}
