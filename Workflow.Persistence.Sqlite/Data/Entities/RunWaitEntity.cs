// <copyright file="RunWaitEntity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Data.Entities;

using LinqToDB.Mapping;

/// <summary>Linq2Db entity mapping for the <c>run_waits</c> table: a node that waits for an answer or a deadline, and the answer.</summary>
[Table("run_waits")]
public class RunWaitEntity
{
    /// <summary>Gets or sets the run.</summary>
    [PrimaryKey(0)]
    [Column("execution_id")]
    [NotNull]
    public string ExecutionId { get; set; } = string.Empty;

    /// <summary>Gets or sets the node.</summary>
    [PrimaryKey(1)]
    [Column("node_id")]
    [NotNull]
    public string NodeId { get; set; } = string.Empty;

    /// <summary>Gets or sets whether the run is parked at this wait (1) or not (0).</summary>
    [Column("open")]
    [NotNull]
    public int Open { get; set; }

    /// <summary>Gets or sets when the wait began. UTC, as ISO-8601 text.</summary>
    [Column("since")]
    [Nullable]
    public string? Since { get; set; }

    /// <summary>Gets or sets when it ends without an answer. UTC, as ISO-8601 text.</summary>
    [Column("deadline")]
    [Nullable]
    public string? Deadline { get; set; }

    /// <summary>Gets or sets when it was answered. UTC, as ISO-8601 text.</summary>
    [Column("answered_at")]
    [Nullable]
    public string? AnsweredAt { get; set; }

    /// <summary>Gets or sets the answer.</summary>
    [Column("payload")]
    [Nullable]
    public byte[]? Payload { get; set; }

    /// <summary>Gets or sets when it ended without an answer. UTC, as ISO-8601 text.</summary>
    [Column("timed_out_at")]
    [Nullable]
    public string? TimedOutAt { get; set; }

    /// <summary>Gets or sets the wait's type, which says who may answer.</summary>
    [Column("wait_type")]
    [Nullable]
    public string? WaitType { get; set; }

    /// <summary>Gets or sets who answered, as a JSON object.</summary>
    [Column("answered_by")]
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
    public string? ReplacedBy { get; set; }

    /// <summary>Gets or sets when to ask again.</summary>
    [Column("remind_at")]
    [Nullable]
    public string? RemindAt { get; set; }

    /// <summary>Gets or sets what to send then, encrypted.</summary>
    [Column("reminder")]
    [Nullable]
    public byte[]? Reminder { get; set; }
}
