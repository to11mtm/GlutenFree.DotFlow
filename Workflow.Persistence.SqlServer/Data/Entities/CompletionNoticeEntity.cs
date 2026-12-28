// <copyright file="CompletionNoticeEntity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data.Entities;

using LinqToDB;
using LinqToDB.Mapping;
using Workflow.Persistence.Models;

/// <summary>Linq2Db entity mapping for the <c>completion_notices</c> table. See <see cref="CompletionNotice"/>.</summary>
[Table("completion_notices")]
public class CompletionNoticeEntity
{
    /// <summary>Gets or sets the notice.</summary>
    [PrimaryKey]
    [Column("id")]
    [NotNull]
    public Guid Id { get; set; }

    /// <summary>Gets or sets the run.</summary>
    [Column("execution_id")]
    [NotNull]
    public Guid ExecutionId { get; set; }

    /// <summary>Gets or sets the endpoint.</summary>
    [Column("endpoint", DataType = DataType.NVarChar, Length = 400)]
    [NotNull]
    public string Endpoint { get; set; } = string.Empty;

    /// <summary>Gets or sets what is sent.</summary>
    [Column("payload", DataType = DataType.NVarChar, Length = int.MaxValue)]
    [NotNull]
    public string Payload { get; set; } = string.Empty;

    /// <summary>Gets or sets where it stands.</summary>
    [Column("state", DataType = DataType.NVarChar, Length = 50)]
    [NotNull]
    public string State { get; set; } = string.Empty;

    /// <summary>Gets or sets when the end was recorded.</summary>
    [Column("created_at")]
    [NotNull]
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Gets or sets since when it is being tried.</summary>
    [Column("since")]
    [NotNull]
    public DateTimeOffset Since { get; set; }

    /// <summary>Gets or sets how often it was tried.</summary>
    [Column("attempts")]
    [NotNull]
    public int Attempts { get; set; }

    /// <summary>Gets or sets when it is due.</summary>
    [Column("next_attempt_at")]
    [NotNull]
    public DateTimeOffset NextAttemptAt { get; set; }

    /// <summary>Gets or sets why the last attempt failed.</summary>
    [Column("last_error", DataType = DataType.NVarChar, Length = int.MaxValue)]
    [Nullable]
    public string? LastError { get; set; }

    /// <summary>Gets or sets when it was confirmed.</summary>
    [Column("delivered_at")]
    [Nullable]
    public DateTimeOffset? DeliveredAt { get; set; }

    /// <summary>Gets or sets the attempt that is under way.</summary>
    [Column("lease")]
    [Nullable]
    public Guid? Lease { get; set; }

    /// <summary>Builds the row.</summary>
    /// <param name="notice">The notice.</param>
    /// <returns>The row.</returns>
    public static CompletionNoticeEntity From(CompletionNotice notice) => new()
    {
        Id = notice.Id,
        ExecutionId = notice.ExecutionId,
        Endpoint = notice.Endpoint,
        Payload = notice.Payload,
        State = notice.State.ToString(),
        CreatedAt = notice.CreatedAt.ToUniversalTime(),
        Since = notice.Since.ToUniversalTime(),
        Attempts = notice.Attempts,
        NextAttemptAt = notice.NextAttemptAt.ToUniversalTime(),
    };

    /// <summary>Converts the row.</summary>
    /// <returns>The notice.</returns>
    public CompletionNotice ToNotice() => new(
        this.Id,
        this.ExecutionId,
        this.Endpoint,
        this.Payload,
        Enum.Parse<CompletionNoticeState>(this.State),
        this.CreatedAt,
        this.Since,
        this.Attempts,
        this.NextAttemptAt,
        this.LastError,
        this.DeliveredAt,
        this.Lease);
}
