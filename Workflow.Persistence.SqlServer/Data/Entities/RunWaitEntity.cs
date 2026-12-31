// <copyright file="RunWaitEntity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data.Entities;

using LinqToDB;
using LinqToDB.Mapping;

/// <summary>Linq2Db entity mapping for the <c>run_waits</c> table: a node that waits for an answer or a deadline, and the answer.</summary>
[Table("run_waits")]
public class RunWaitEntity
{
    /// <summary>Gets or sets the run.</summary>
    [PrimaryKey(0)]
    [Column("execution_id")]
    [NotNull]
    public Guid ExecutionId { get; set; }

    /// <summary>Gets or sets the node.</summary>
    [PrimaryKey(1)]
    [Column("node_id", DataType = DataType.NVarChar, Length = 440)]
    [NotNull]
    public string NodeId { get; set; } = string.Empty;

    /// <summary>Gets or sets whether the run is parked at this wait.</summary>
    [Column("open")]
    [NotNull]
    public bool Open { get; set; }

    /// <summary>Gets or sets when the wait began.</summary>
    [Column("since")]
    [Nullable]
    public DateTimeOffset? Since { get; set; }

    /// <summary>Gets or sets when it ends without an answer.</summary>
    [Column("deadline")]
    [Nullable]
    public DateTimeOffset? Deadline { get; set; }

    /// <summary>Gets or sets when it was answered.</summary>
    [Column("answered_at")]
    [Nullable]
    public DateTimeOffset? AnsweredAt { get; set; }

    /// <summary>Gets or sets the answer.</summary>
    [Column("payload", DataType = DataType.VarBinary, Length = int.MaxValue)]
    [Nullable]
    public byte[]? Payload { get; set; }

    /// <summary>Gets or sets when it ended without an answer.</summary>
    [Column("timed_out_at")]
    [Nullable]
    public DateTimeOffset? TimedOutAt { get; set; }

    /// <summary>Gets or sets the wait's type, which says who may answer.</summary>
    [Column("wait_type", DataType = DataType.NVarChar, Length = 200)]
    [Nullable]
    public string? WaitType { get; set; }

    /// <summary>Gets or sets who answered, as a JSON object.</summary>
    [Column("answered_by", DataType = DataType.NVarChar, Length = int.MaxValue)]
    [Nullable]
    public string? AnsweredBy { get; set; }

    /// <summary>Gets or sets what an approval asks, encrypted.</summary>
    [Column("question")]
    [Nullable]
    public byte[]? Question { get; set; }

    /// <summary>Gets or sets an approval's own reference.</summary>
    [Column("reference")]
    [Nullable]
    public string? Reference { get; set; }

    /// <summary>Gets or sets the run that took the reference. The wait counts as timed out then, for everything that only asks whether it is over.</summary>
    [Column("replaced_by")]
    [Nullable]
    public Guid? ReplacedBy { get; set; }

    /// <summary>Gets or sets when to ask again.</summary>
    [Column("remind_at")]
    [Nullable]
    public DateTimeOffset? RemindAt { get; set; }

    /// <summary>Gets or sets what to send then, encrypted.</summary>
    [Column("reminder")]
    [Nullable]
    public byte[]? Reminder { get; set; }
}
