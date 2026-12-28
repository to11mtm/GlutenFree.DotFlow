// <copyright file="JsonRows.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data;

using System.Text.Encodings.Web;
using System.Text.Json;
using LinqToDB;
using LinqToDB.Data;
using Workflow.Persistence.SqlServer.Data.Entities;

/// <summary>Rows that are sent to SQL Server as one parameter, to insert many with one statement.</summary>
/// <remarks>
/// <c>BulkCopy</c> with parameters has one for each value, so each number of rows is another statement that SQL Server has to compile. Measured with
/// 100 node records: 26 ms, or 32 ms for a number that is new, against 4 ms and 2 ms this way. The source of the rows is SQL, because linq2db
/// has nothing for <c>OPENJSON</c>; the insert is linq2db's. Texts have no length here, so that the table refuses one that is too long.
/// </remarks>
internal static class JsonRows
{
    // The standard encoder writes each quote as six characters, and the values are JSON themselves.
    private static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Inserts node records, all or none.</summary>
    /// <param name="db">The connection.</param>
    /// <param name="nodes">The records.</param>
    /// <returns>A task that ends when they are saved.</returns>
    public static Task InsertAsync(WorkflowDataConnection db, IReadOnlyList<ExecutionNodeEntity> nodes)
        => db.FromSql<ExecutionNodeEntity>(
                $"""
                SELECT * FROM OPENJSON({Parameter(nodes)}) WITH (
                    execution_id UNIQUEIDENTIFIER '$.ExecutionId',
                    node_id NVARCHAR(MAX) '$.NodeId',
                    state NVARCHAR(MAX) '$.State',
                    started_at DATETIMEOFFSET(7) '$.StartedAt',
                    completed_at DATETIMEOFFSET(7) '$.CompletedAt',
                    inputs NVARCHAR(MAX) '$.Inputs',
                    outputs NVARCHAR(MAX) '$.Outputs',
                    error NVARCHAR(MAX) '$.Error',
                    duration_ms BIGINT '$.DurationMs',
                    loop_id NVARCHAR(MAX) '$.LoopId',
                    loop_iteration INT '$.LoopIteration',
                    sub_graph_id NVARCHAR(MAX) '$.SubGraphId',
                    metadata NVARCHAR(MAX) '$.Metadata')
                """)
            .InsertAsync(
                db.ExecutionNodes,
                n => new ExecutionNodeEntity
                {
                    ExecutionId = n.ExecutionId,
                    NodeId = n.NodeId,
                    State = n.State,
                    StartedAt = n.StartedAt,
                    CompletedAt = n.CompletedAt,
                    Inputs = n.Inputs,
                    Outputs = n.Outputs,
                    Error = n.Error,
                    DurationMs = n.DurationMs,
                    LoopId = n.LoopId,
                    LoopIteration = n.LoopIteration,
                    SubGraphId = n.SubGraphId,
                    Metadata = n.Metadata,
                });

    /// <summary>Inserts versions of variables, all or none.</summary>
    /// <param name="db">The connection.</param>
    /// <param name="variables">The versions.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that ends when they are saved.</returns>
    public static Task InsertAsync(WorkflowDataConnection db, IReadOnlyList<VariableEntity> variables, CancellationToken ct)
        => db.FromSql<VariableEntity>(
                $"""
                SELECT * FROM OPENJSON({Parameter(variables)}) WITH (
                    scope_kind NVARCHAR(MAX) '$.ScopeKind',
                    scope_id UNIQUEIDENTIFIER '$.ScopeId',
                    name NVARCHAR(MAX) '$.Name',
                    value NVARCHAR(MAX) '$.Value',
                    value_type NVARCHAR(MAX) '$.ValueType',
                    version INT '$.Version',
                    created_at DATETIMEOFFSET(7) '$.CreatedAt',
                    updated_at DATETIMEOFFSET(7) '$.UpdatedAt')
                """)
            .InsertAsync(
                db.Variables,
                v => new VariableEntity
                {
                    ScopeKind = v.ScopeKind,
                    ScopeId = v.ScopeId,
                    Name = v.Name,
                    Value = v.Value,
                    ValueType = v.ValueType,
                    Version = v.Version,
                    CreatedAt = v.CreatedAt,
                    UpdatedAt = v.UpdatedAt,
                },
                ct);

    private static DataParameter Parameter<T>(IReadOnlyList<T> rows) => new("rows", JsonSerializer.Serialize(rows, Options), DataType.NVarChar);
}
