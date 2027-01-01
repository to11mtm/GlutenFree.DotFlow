// <copyright file="WorkflowEntity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data.Entities;

using LinqToDB;
using LinqToDB.Mapping;

/// <summary>
/// 📋 Linq2Db entity mapping for the <c>workflows</c> table~ ✨💖
/// </summary>
[Table("workflows")]
public class WorkflowEntity
{
    /// <summary>Gets or sets the workflow UUID~ 🆔.</summary>
    [PrimaryKey]
    [Column("id")]
    public Guid Id { get; set; }

    /// <summary>Gets or sets the workflow name~ 🏷️.</summary>
    [Column("name", DataType = DataType.NVarChar, Length = 500)]
    [NotNull]
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional description~ 📝.</summary>
    [Column("description", DataType = DataType.NVarChar, Length = 2000)]
    [Nullable]
    public string? Description { get; set; }

    /// <summary>Gets or sets the serialized <c>WorkflowDefinition</c> as JSON text, exactly as written~ 📦.</summary>
    [Column("definition", DataType = DataType.NVarChar, Length = int.MaxValue)]
    [NotNull]
    public string Definition { get; set; } = string.Empty;

    /// <summary>Gets or sets the semantic version string~ 📊.</summary>
    [Column("version", DataType = DataType.NVarChar, Length = 50)]
    [NotNull]
    public string Version { get; set; } = string.Empty;

    /// <summary>Gets or sets whether the workflow is active (not soft-deleted)~ 🔘.</summary>
    [Column("is_active")]
    [NotNull]
    public bool IsActive { get; set; } = true;

    /// <summary>Gets or sets the UTC creation timestamp~ 📅.</summary>
    [Column("created_at")]
    [NotNull]
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Gets or sets the UTC last-updated timestamp~ 🔄.</summary>
    [Column("updated_at")]
    [NotNull]
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Gets or sets the tags as a JSON array (nullable)~ 🏷️.</summary>
    [Column("tags", DataType = DataType.NVarChar, Length = int.MaxValue)]
    [Nullable]
    public string? Tags { get; set; }

    /// <summary>Gets or sets the number of the current revision.</summary>
    [Column("revision")]
    [NotNull]
    public int Revision { get; set; } = 1;

    /// <summary>Gets or sets the metadata as JSON text (nullable)~ 🗂️.</summary>
    [Column("metadata", DataType = DataType.NVarChar, Length = int.MaxValue)]
    [Nullable]
    public string? Metadata { get; set; }

    /// <summary>Gets or sets the message source that starts it.</summary>
    [Column("message_source")]
    [Nullable]
    public string? MessageSource { get; set; }
}
