// <copyright file="ExecutionNodeEntity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data.Entities;

using LinqToDB;
using LinqToDB.Mapping;

/// <summary>
/// 🌸 Linq2Db entity mapping for the <c>execution_nodes</c> table~ ✨💖
/// </summary>
[Table("execution_nodes")]
public class ExecutionNodeEntity
{
    /// <summary>Gets or sets the auto-increment primary key (BIGSERIAL)~ 🔢.</summary>
    [PrimaryKey(1)]
    [Identity]
    [Column("id")]
    public long Id { get; set; }

    /// <summary>Gets or sets the parent execution UUID~ 📊.</summary>
    [PrimaryKey(0)]
    [Column("execution_id")]
    [NotNull]
    public Guid ExecutionId { get; set; }

    /// <summary>Gets or sets the node identifier within the workflow definition~ 🧩.</summary>
    [Column("node_id", DataType = DataType.NVarChar, Length = 440)]
    [NotNull]
    public string NodeId { get; set; } = string.Empty;

    /// <summary>Gets or sets the <c>NodeExecutionState</c> enum name~ 🔄.</summary>
    [Column("state", DataType = DataType.NVarChar, Length = 50)]
    [NotNull]
    public string State { get; set; } = string.Empty;

    /// <summary>Gets or sets the UTC start timestamp~ ⏱️.</summary>
    [Column("started_at")]
    [NotNull]
    public DateTimeOffset StartedAt { get; set; }

    /// <summary>Gets or sets the UTC completion timestamp (nullable)~ ⏹️.</summary>
    [Column("completed_at")]
    [Nullable]
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>Gets or sets JSON-serialized node inputs (nullable)~ 📥.</summary>
    [Column("inputs", DataType = DataType.NVarChar, Length = int.MaxValue)]
    [Nullable]
    public string? Inputs { get; set; }

    /// <summary>Gets or sets JSON-serialized node outputs (nullable)~ 📤.</summary>
    [Column("outputs", DataType = DataType.NVarChar, Length = int.MaxValue)]
    [Nullable]
    public string? Outputs { get; set; }

    /// <summary>Gets or sets error message (nullable)~ ❌.</summary>
    [Column("error", DataType = DataType.NVarChar, Length = int.MaxValue)]
    [Nullable]
    public string? Error { get; set; }

    /// <summary>Gets or sets the node duration in milliseconds (nullable)~ ⏲️.</summary>
    [Column("duration_ms")]
    [Nullable]
    public long? DurationMs { get; set; }

    /// <summary>Gets or sets the innermost loop's id (nullable, migration 4).</summary>
    [Column("loop_id", DataType = DataType.NVarChar, Length = int.MaxValue)]
    [Nullable]
    public string? LoopId { get; set; }

    /// <summary>Gets or sets the innermost loop's 1-based iteration (nullable, migration 4).</summary>
    [Column("loop_iteration")]
    [Nullable]
    public int? LoopIteration { get; set; }

    /// <summary>Gets or sets the body sub-graph id (nullable, migration 4).</summary>
    [Column("sub_graph_id", DataType = DataType.NVarChar, Length = int.MaxValue)]
    [Nullable]
    public string? SubGraphId { get; set; }

    /// <summary>Gets or sets the record's metadata (scope path, branch, skip reason…) as JSON (nullable, migration 4).</summary>
    [Column("metadata", DataType = DataType.NVarChar, Length = int.MaxValue)]
    [Nullable]
    public string? Metadata { get; set; }
}
