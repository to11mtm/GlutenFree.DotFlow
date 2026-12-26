// <copyright file="AuditEntity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Data.Entities;

using System.Text.Json;
using LinqToDB.Mapping;
using Workflow.Persistence.Models;

/// <summary>Linq2Db entity mapping for the <c>audit_log</c> table. Rows are inserted and never changed.</summary>
[Table("audit_log")]
public class AuditEntity
{
    /// <summary>Gets or sets the row number.</summary>
    [PrimaryKey]
    [Identity]
    [Column("id")]
    public long Id { get; set; }

    /// <summary>Gets or sets when it happened.</summary>
    [Column("at")]
    [NotNull]
    public string At { get; set; } = string.Empty;

    /// <summary>Gets or sets who did it (null: unknown).</summary>
    [Column("actor")]
    [Nullable]
    public string? Actor { get; set; }

    /// <summary>Gets or sets whether the actor signed in, rather than only naming itself.</summary>
    [Column("actor_verified")]
    [NotNull]
    public int ActorVerified { get; set; }

    /// <summary>Gets or sets what was done.</summary>
    [Column("action")]
    [NotNull]
    public string Action { get; set; } = string.Empty;

    /// <summary>Gets or sets the kind of target.</summary>
    [Column("target_type")]
    [NotNull]
    public string TargetType { get; set; } = string.Empty;

    /// <summary>Gets or sets the id of the target.</summary>
    [Column("target_id")]
    [NotNull]
    public string TargetId { get; set; } = string.Empty;

    /// <summary>Gets or sets the workflow revision concerned.</summary>
    [Column("workflow_revision")]
    [Nullable]
    public int? WorkflowRevision { get; set; }

    /// <summary>Gets or sets the caller's reference.</summary>
    [Column("correlation_id")]
    [Nullable]
    public string? CorrelationId { get; set; }

    /// <summary>Gets or sets names and ids as a JSON object.</summary>
    [Column("details")]
    [NotNull]
    public string Details { get; set; } = "{}";

    /// <summary>Builds the row for an entry, as of now.</summary>
    /// <param name="entry">The entry.</param>
    /// <returns>The row.</returns>
    public static AuditEntity From(AuditEntry entry) => new()
    {
        At = DateTimeOffset.UtcNow.ToString("O"),
        Actor = entry.Change.Actor,
        ActorVerified = entry.Change.ActorVerified ? 1 : 0,
        Action = entry.Action,
        TargetType = entry.TargetType,
        TargetId = entry.TargetId.ToString(),
        WorkflowRevision = entry.WorkflowRevision,
        CorrelationId = entry.Change.CorrelationId,
        Details = JsonSerializer.Serialize(entry.Details ?? new Dictionary<string, string>()),
    };

    /// <summary>Builds the row for a change to a workflow.</summary>
    /// <param name="change">Who did it.</param>
    /// <param name="action">One of <see cref="AuditActions"/>.</param>
    /// <param name="workflow">The workflow row after the change (before it, for a purge).</param>
    /// <returns>The row.</returns>
    public static AuditEntity From(ChangeContext? change, string action, WorkflowEntity workflow) => From(new AuditEntry(
        change ?? ChangeContext.Unknown,
        action,
        AuditTargets.Workflow,
        Guid.Parse(workflow.Id),
        workflow.Revision,
        new Dictionary<string, string> { ["name"] = workflow.Name, ["version"] = workflow.Version }));

    /// <summary>Converts the row.</summary>
    /// <returns>The record.</returns>
    public AuditRecord ToRecord() => new(
        this.Id,
        DateTimeOffset.Parse(this.At, null, System.Globalization.DateTimeStyles.RoundtripKind),
        this.Actor,
        this.ActorVerified == 1,
        this.Action,
        this.TargetType,
        Guid.Parse(this.TargetId),
        this.WorkflowRevision,
        this.CorrelationId,
        JsonSerializer.Deserialize<Dictionary<string, string>>(this.Details) ?? new Dictionary<string, string>());
}
