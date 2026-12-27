// <copyright file="DistributedLockEntity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data.Entities;

using LinqToDB;
using LinqToDB.Mapping;

/// <summary>Linq2Db entity mapping for the <c>distributed_locks</c> table.</summary>
[Table("distributed_locks")]
public class DistributedLockEntity
{
    /// <summary>Gets or sets the name of the lock.</summary>
    [PrimaryKey(0)]
    [Column("name", DataType = DataType.NVarChar, Length = 450)]
    [NotNull]
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets who holds it, or held it last.</summary>
    [Column("owner_id", DataType = DataType.NVarChar, Length = 100)]
    [NotNull]
    public string OwnerId { get; set; } = string.Empty;

    /// <summary>Gets or sets the fencing token; it only goes up.</summary>
    [Column("fencing_token")]
    [NotNull]
    public long FencingToken { get; set; }

    /// <summary>Gets or sets when the lease ends, on the database's clock.</summary>
    [Column("expires_at")]
    [NotNull]
    public DateTimeOffset ExpiresAt { get; set; }
}
