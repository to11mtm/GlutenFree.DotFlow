// <copyright file="WorkflowRevisionEntity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data.Entities;

using LinqToDB;
using LinqToDB.Mapping;

/// <summary>Linq2Db entity mapping for the <c>workflow_revisions</c> table. Rows are inserted and never changed.</summary>
[Table("workflow_revisions")]
public class WorkflowRevisionEntity
{
    /// <summary>Gets or sets the workflow id.</summary>
    [PrimaryKey(1)]
    [Column("workflow_id")]
    [NotNull]
    public Guid WorkflowId { get; set; }

    /// <summary>Gets or sets the revision number, counting from 1.</summary>
    [PrimaryKey(2)]
    [Column("revision")]
    [NotNull]
    public int Revision { get; set; }

    /// <summary>Gets or sets the definition JSON as saved.</summary>
    [Column("definition", DataType = DataType.NVarChar, Length = int.MaxValue)]
    [NotNull]
    public string Definition { get; set; } = string.Empty;

    /// <summary>Gets or sets the version text of the definition.</summary>
    [Column("version_label", DataType = DataType.NVarChar, Length = 50)]
    [NotNull]
    public string VersionLabel { get; set; } = string.Empty;

    /// <summary>Gets or sets when it was saved.</summary>
    [Column("saved_at")]
    [NotNull]
    public DateTimeOffset SavedAt { get; set; }

    /// <summary>Gets or sets who saved it (null: unknown).</summary>
    [Column("saved_by", DataType = DataType.NVarChar, Length = int.MaxValue)]
    [Nullable]
    public string? SavedBy { get; set; }
}
