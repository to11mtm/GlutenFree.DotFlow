// <copyright file="ExecutionOwnerEntity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data.Entities;

using LinqToDB;
using LinqToDB.Mapping;

/// <summary>Linq2Db entity mapping for the <c>execution_ownership</c> table: which server has a run, and its checkpoint.</summary>
[Table("execution_ownership")]
public class ExecutionOwnerEntity
{
    /// <summary>Gets or sets the run.</summary>
    [PrimaryKey(0)]
    [Column("execution_id")]
    [NotNull]
    public Guid ExecutionId { get; set; }

    /// <summary>Gets or sets the workflow.</summary>
    [Column("workflow_id")]
    [NotNull]
    public Guid WorkflowId { get; set; }

    /// <summary>Gets or sets the owner.</summary>
    [Column("owner", DataType = DataType.NVarChar, Length = 500)]
    [NotNull]
    public string Owner { get; set; } = string.Empty;

    /// <summary>Gets or sets whether the run can go on from its checkpoint.</summary>
    [Column("resumable")]
    [NotNull]
    public bool Resumable { get; set; }

    /// <summary>Gets or sets the number of the checkpoint; it only goes up.</summary>
    [Column("sequence")]
    [NotNull]
    public long Sequence { get; set; }

    /// <summary>Gets or sets the encrypted checkpoint.</summary>
    [Column("checkpoint", DataType = DataType.VarBinary, Length = int.MaxValue)]
    [Nullable]
    public byte[]? Checkpoint { get; set; }

    /// <summary>Gets or sets whether the run was taken after a wait and hasn't begun anything since.</summary>
    [Column("just_taken")]
    [NotNull]
    public bool JustTaken { get; set; }

    /// <summary>Gets or sets when the row changed, on the database's clock.</summary>
    [Column("updated_at")]
    [NotNull]
    public DateTimeOffset UpdatedAt { get; set; }
}
