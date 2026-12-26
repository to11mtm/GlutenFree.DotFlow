// <copyright file="CompletionNoticeEntity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Data.Entities;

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
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the run.</summary>
    [Column("execution_id")]
    [NotNull]
    public string ExecutionId { get; set; } = string.Empty;

    /// <summary>Gets or sets the endpoint.</summary>
    [Column("endpoint")]
    [NotNull]
    public string Endpoint { get; set; } = string.Empty;

    /// <summary>Gets or sets what is sent.</summary>
    [Column("payload")]
    [NotNull]
    public string Payload { get; set; } = string.Empty;

    /// <summary>Gets or sets where it stands.</summary>
    [Column("state")]
    [NotNull]
    public string State { get; set; } = string.Empty;

    /// <summary>Gets or sets when the end was recorded.</summary>
    [Column("created_at")]
    [NotNull]
    public string CreatedAt { get; set; } = string.Empty;

    /// <summary>Gets or sets since when it is being tried.</summary>
    [Column("since")]
    [NotNull]
    public string Since { get; set; } = string.Empty;

    /// <summary>Gets or sets how often it was tried.</summary>
    [Column("attempts")]
    [NotNull]
    public int Attempts { get; set; }

    /// <summary>Gets or sets when it is due.</summary>
    [Column("next_attempt_at")]
    [NotNull]
    public string NextAttemptAt { get; set; } = string.Empty;

    /// <summary>Gets or sets why the last attempt failed.</summary>
    [Column("last_error")]
    [Nullable]
    public string? LastError { get; set; }

    /// <summary>Gets or sets when it was confirmed.</summary>
    [Column("delivered_at")]
    [Nullable]
    public string? DeliveredAt { get; set; }

    /// <summary>Gets or sets the attempt that is under way.</summary>
    [Column("lease")]
    [Nullable]
    public string? Lease { get; set; }

    /// <summary>Builds the row.</summary>
    /// <param name="notice">The notice.</param>
    /// <returns>The row.</returns>
    public static CompletionNoticeEntity From(CompletionNotice notice) => new()
    {
        Id = notice.Id.ToString(),
        ExecutionId = notice.ExecutionId.ToString(),
        Endpoint = notice.Endpoint,
        Payload = notice.Payload,
        State = notice.State.ToString(),
        CreatedAt = notice.CreatedAt.ToUniversalTime().ToString("O"),
        Since = notice.Since.ToUniversalTime().ToString("O"),
        Attempts = notice.Attempts,
        NextAttemptAt = notice.NextAttemptAt.ToUniversalTime().ToString("O"),
    };

    /// <summary>Converts the row.</summary>
    /// <returns>The notice.</returns>
    public CompletionNotice ToNotice() => new(
        Guid.Parse(this.Id),
        Guid.Parse(this.ExecutionId),
        this.Endpoint,
        this.Payload,
        Enum.Parse<CompletionNoticeState>(this.State),
        DateTimeOffset.Parse(this.CreatedAt, null, System.Globalization.DateTimeStyles.RoundtripKind),
        DateTimeOffset.Parse(this.Since, null, System.Globalization.DateTimeStyles.RoundtripKind),
        this.Attempts,
        DateTimeOffset.Parse(this.NextAttemptAt, null, System.Globalization.DateTimeStyles.RoundtripKind),
        this.LastError,
        this.DeliveredAt is null ? null : DateTimeOffset.Parse(this.DeliveredAt, null, System.Globalization.DateTimeStyles.RoundtripKind),
        this.Lease is null ? null : Guid.Parse(this.Lease));
}
