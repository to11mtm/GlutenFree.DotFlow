// <copyright file="DbConnectionEntity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Data.Entities;

using LinqToDB.Mapping;

/// <summary>Linq2Db entity mapping for the <c>db_connections</c> table. Its unique index is on the lower case of the id.</summary>
[Table("db_connections")]
public class DbConnectionEntity
{
    /// <summary>Gets or sets the id, case-insensitive.</summary>
    [Column("connection_id")]
    [NotNull]
    public string ConnectionId { get; set; } = string.Empty;

    /// <summary>Gets or sets the provider key.</summary>
    [Column("provider_key")]
    [NotNull]
    public string ProviderKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the encrypted connection string.</summary>
    [Column("connection_string_encrypted")]
    [NotNull]
    public string ConnectionStringEncrypted { get; set; } = string.Empty;

    /// <summary>Gets or sets the display name.</summary>
    [Column("display_name")]
    [Nullable]
    public string? DisplayName { get; set; }

    /// <summary>Gets or sets whether it can be used.</summary>
    [Column("enabled")]
    [NotNull]
    public bool Enabled { get; set; }
}
