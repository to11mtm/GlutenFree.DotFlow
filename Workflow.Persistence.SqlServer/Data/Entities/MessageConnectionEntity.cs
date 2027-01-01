// <copyright file="MessageConnectionEntity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data.Entities;

using LinqToDB.Mapping;

/// <summary>Linq2Db entity mapping for the <c>message_connections</c> table.</summary>
[Table("message_connections")]
public class MessageConnectionEntity
{
    /// <summary>Gets or sets the name.</summary>
    [PrimaryKey]
    [Column("id")]
    [NotNull]
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets what it is.</summary>
    [Column("kind")]
    [NotNull]
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the address and the credentials, encrypted.</summary>
    [Column("settings")]
    [NotNull]
    public byte[] Settings { get; set; } = System.Array.Empty<byte>();

    /// <summary>Gets or sets the workflows that may ask through it, as a JSON list; null: all.</summary>
    [Column("workflows")]
    [Nullable]
    public string? Workflows { get; set; }

    /// <summary>Gets or sets whether the server's settings define it.</summary>
    [Column("from_settings")]
    [NotNull]
    public bool FromSettings { get; set; }
}
