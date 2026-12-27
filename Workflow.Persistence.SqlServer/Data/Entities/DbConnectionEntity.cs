// <copyright file="DbConnectionEntity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data.Entities;

using LinqToDB;
using LinqToDB.Mapping;

/// <summary>Linq2Db entity mapping for the <c>db_connections</c> table. Its unique index is on the lower case of the id.</summary>
[Table("db_connections")]
public class DbConnectionEntity
{
    /// <summary>Gets or sets the id in lower case, which is how it is found.</summary>
    [PrimaryKey]
    [Column("connection_key", DataType = DataType.NVarChar, Length = 225)]
    [NotNull]
    public string ConnectionKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the id, case-insensitive.</summary>
    [Column("connection_id", DataType = DataType.NVarChar, Length = 225)]
    [NotNull]
    public string ConnectionId { get; set; } = string.Empty;

    /// <summary>Gets or sets the provider key.</summary>
    [Column("provider_key", DataType = DataType.NVarChar, Length = 100)]
    [NotNull]
    public string ProviderKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the encrypted connection string.</summary>
    [Column("connection_string_encrypted", DataType = DataType.NVarChar, Length = int.MaxValue)]
    [NotNull]
    public string ConnectionStringEncrypted { get; set; } = string.Empty;

    /// <summary>Gets or sets the display name.</summary>
    [Column("display_name", DataType = DataType.NVarChar, Length = int.MaxValue)]
    [Nullable]
    public string? DisplayName { get; set; }

    /// <summary>Gets or sets whether it can be used.</summary>
    [Column("enabled")]
    [NotNull]
    public bool Enabled { get; set; }
}
