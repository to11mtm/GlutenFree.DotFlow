// <copyright file="MessageSourceEntities.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Data.Entities;

using LinqToDB.Mapping;

/// <summary>Linq2Db entity mapping for the <c>message_sources</c> table.</summary>
[Table("message_sources")]
public class MessageSourceEntity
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

    /// <summary>Gets or sets the settings, encrypted.</summary>
    [Column("settings")]
    [NotNull]
    public byte[] Settings { get; set; } = System.Array.Empty<byte>();

    /// <summary>Gets or sets whether its messages are taken.</summary>
    [Column("enabled")]
    [NotNull]
    public int Enabled { get; set; }

    /// <summary>Gets or sets the workflows it may start, as a JSON list; null: all.</summary>
    [Column("workflows")]
    [Nullable]
    public string? Workflows { get; set; }

    /// <summary>Gets or sets whether the server's settings define it.</summary>
    [Column("from_settings")]
    [NotNull]
    public int FromSettings { get; set; }
}

/// <summary>Linq2Db entity mapping for the <c>source_messages</c> table.</summary>
[Table("source_messages")]
public class SourceMessageEntity
{
    /// <summary>Gets or sets our id of the message.</summary>
    [PrimaryKey]
    [Column("id")]
    [NotNull]
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the source.</summary>
    [Column("source")]
    [NotNull]
    public string Source { get; set; } = string.Empty;

    /// <summary>Gets or sets the sender's id of the message.</summary>
    [Column("message_id")]
    [Nullable]
    public string? MessageId { get; set; }

    /// <summary>Gets or sets when it came. UTC, as ISO-8601 text.</summary>
    [Column("received_at")]
    [NotNull]
    public string ReceivedAt { get; set; } = string.Empty;

    /// <summary>Gets or sets what became of it.</summary>
    [Column("outcome")]
    [NotNull]
    public string Outcome { get; set; } = string.Empty;

    /// <summary>Gets or sets more about that.</summary>
    [Column("detail")]
    [Nullable]
    public string? Detail { get; set; }

    /// <summary>Gets or sets the message, encrypted.</summary>
    [Column("message")]
    [NotNull]
    public byte[] Message { get; set; } = System.Array.Empty<byte>();
}
