// <copyright file="Migration_014_RunWaits.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Migrations;

using FluentMigrator;

/// <summary>Creates <c>run_waits</c>: nodes that wait for an answer or a deadline, and the answers.</summary>
[Migration(14)]
public sealed class Migration_014_RunWaits : Migration
{
    /// <inheritdoc/>
    public override void Up()
    {
        // open: the run is parked at this wait. A wait that is over keeps its row until the run ends, to refuse
        // or repeat a late answer.
        Execute.Sql(
            """
            CREATE TABLE run_waits (
                execution_id UUID NOT NULL,
                node_id TEXT NOT NULL,
                open BOOLEAN NOT NULL,
                since TIMESTAMPTZ NULL,
                deadline TIMESTAMPTZ NULL,
                answered_at TIMESTAMPTZ NULL,
                payload BYTEA NULL,
                timed_out_at TIMESTAMPTZ NULL,
                PRIMARY KEY (execution_id, node_id)
            );
            """);
        Execute.Sql("CREATE INDEX ix_run_waits_deadline ON run_waits (deadline) WHERE open;");
        Execute.Sql("CREATE INDEX ix_run_waits_answered ON run_waits (answered_at) WHERE open AND answered_at IS NOT NULL;");
    }

    /// <inheritdoc/>
    public override void Down() => Delete.Table("run_waits");
}
