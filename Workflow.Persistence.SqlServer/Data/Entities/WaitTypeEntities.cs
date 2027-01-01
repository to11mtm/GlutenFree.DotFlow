// <copyright file="WaitTypeEntities.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data.Entities;

using LinqToDB;
using LinqToDB.Mapping;

/// <summary>Linq2Db entity mapping for the <c>wait_types</c> table.</summary>
[Table("wait_types")]
public class WaitTypeEntity
{
    /// <summary>Gets or sets the type's name.</summary>
    [PrimaryKey]
    [Column("id", DataType = DataType.NVarChar, Length = 200)]
    [NotNull]
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets what people see.</summary>
    [Column("display_name", DataType = DataType.NVarChar, Length = 200)]
    [Nullable]
    public string? DisplayName { get; set; }

    /// <summary>Gets or sets whether the server's settings define it.</summary>
    [Column("from_settings")]
    [NotNull]
    public bool FromSettings { get; set; }

    /// <summary>Gets or sets whether a new approval replaces an older one with the same reference.</summary>
    [Column("replaces")]
    [NotNull]
    public bool Replaces { get; set; }

    /// <summary>Gets or sets how messages answer, as JSON.</summary>
    [Column("answers")]
    [Nullable]
    public string? Answers { get; set; }
}

/// <summary>Linq2Db entity mapping for the <c>wait_type_responders</c> table: who may answer the waits of a type.</summary>
[Table("wait_type_responders")]
public class WaitTypeResponderEntity
{
    /// <summary>Gets or sets the type.</summary>
    [PrimaryKey(0)]
    [Column("wait_type", DataType = DataType.NVarChar, Length = 200)]
    [NotNull]
    public string WaitType { get; set; } = string.Empty;

    /// <summary>Gets or sets what <see cref="Value"/> is: <c>role</c> or <c>caller</c>.</summary>
    [PrimaryKey(1)]
    [Column("kind", DataType = DataType.NVarChar, Length = 20)]
    [NotNull]
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the role or the caller's id.</summary>
    [PrimaryKey(2)]
    [Column("value", DataType = DataType.NVarChar, Length = 200)]
    [NotNull]
    public string Value { get; set; } = string.Empty;
}

/// <summary>Linq2Db entity mapping for the <c>wait_type_ways</c> table: the ways an answer to a type can come.</summary>
[Table("wait_type_ways")]
public class WaitTypeWayEntity
{
    /// <summary>Gets or sets the type.</summary>
    [PrimaryKey(0)]
    [Column("wait_type", DataType = DataType.NVarChar, Length = 200)]
    [NotNull]
    public string WaitType { get; set; } = string.Empty;

    /// <summary>Gets or sets the way.</summary>
    [PrimaryKey(1)]
    [Column("way", DataType = DataType.NVarChar, Length = 200)]
    [NotNull]
    public string Way { get; set; } = string.Empty;
}
