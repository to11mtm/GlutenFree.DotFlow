// <copyright file="AuditModels.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Models;

/// <summary>The actions the audit log records.</summary>
public static class AuditActions
{
    /// <summary>A workflow was created.</summary>
    public const string WorkflowCreate = "workflow.create";

    /// <summary>A new revision of a workflow was saved.</summary>
    public const string WorkflowSave = "workflow.save";

    /// <summary>A workflow was deleted; it can be restored.</summary>
    public const string WorkflowDelete = "workflow.delete";

    /// <summary>A deleted workflow was restored.</summary>
    public const string WorkflowRestore = "workflow.restore";

    /// <summary>A workflow and its runs were removed for good.</summary>
    public const string WorkflowPurge = "workflow.purge";

    /// <summary>Someone asked to cancel a run. Whether it ended cancelled is on the run record.</summary>
    public const string RunCancel = "run.cancel";

    /// <summary>Who may answer the waits of a type was changed, or the type was added.</summary>
    public const string WaitTypeSave = "wait-type.save";

    /// <summary>A type of waits was deleted.</summary>
    public const string WaitTypeDelete = "wait-type.delete";

    /// <summary>A message source was added or changed.</summary>
    public const string MessageSourceSave = "message-source.save";

    /// <summary>A message source was deleted.</summary>
    public const string MessageSourceDelete = "message-source.delete";

    /// <summary>A connection to a message broker was added or changed.</summary>
    public const string MessageConnectionSave = "message-connection.save";

    /// <summary>A connection to a message broker was deleted.</summary>
    public const string MessageConnectionDelete = "message-connection.delete";
}

/// <summary>The kinds of things an audit row is about.</summary>
public static class AuditTargets
{
    /// <summary>A workflow.</summary>
    public const string Workflow = "workflow";

    /// <summary>A run (execution).</summary>
    public const string Run = "run";

    /// <summary>A type of waits. Its id is made from its name, which is in the details.</summary>
    public const string WaitType = "wait-type";

    /// <summary>A message source. Its id is made from its name, which is in the details.</summary>
    public const string MessageSource = "message-source";

    /// <summary>A connection to a message broker. Its id is made from its name, which is in the details.</summary>
    public const string MessageConnection = "message-connection";
}

/// <summary>Something to write to the audit log.</summary>
/// <param name="Change">Who did it.</param>
/// <param name="Action">One of <see cref="AuditActions"/>.</param>
/// <param name="TargetType">One of <see cref="AuditTargets"/>.</param>
/// <param name="TargetId">The id of the target.</param>
/// <param name="WorkflowRevision">The workflow revision concerned, if known.</param>
/// <param name="Details">Names and ids only: rows outlive a purge, so never definitions or values.</param>
public sealed record AuditEntry(
    ChangeContext Change,
    string Action,
    string TargetType,
    Guid TargetId,
    int? WorkflowRevision = null,
    IReadOnlyDictionary<string, string>? Details = null);

/// <summary>A row of the audit log.</summary>
/// <param name="Id">The row number; later rows have higher ones.</param>
/// <param name="At">When it happened.</param>
/// <param name="Actor">Who did it. Null when unknown.</param>
/// <param name="ActorVerified">False when the caller only claimed the name.</param>
/// <param name="Action">What was done.</param>
/// <param name="TargetType">The kind of target.</param>
/// <param name="TargetId">The id of the target.</param>
/// <param name="WorkflowRevision">The workflow revision concerned, if known.</param>
/// <param name="CorrelationId">The caller's own reference, if it sent one.</param>
/// <param name="Details">Names and ids that help to read the row.</param>
public sealed record AuditRecord(
    long Id,
    DateTimeOffset At,
    string? Actor,
    bool ActorVerified,
    string Action,
    string TargetType,
    Guid TargetId,
    int? WorkflowRevision,
    string? CorrelationId,
    IReadOnlyDictionary<string, string> Details);

/// <summary>Which audit rows to list. Everything that is set must match.</summary>
/// <param name="Actor">The exact actor.</param>
/// <param name="Action">The exact action.</param>
/// <param name="TargetType">The exact kind of target.</param>
/// <param name="TargetId">The target.</param>
/// <param name="From">The earliest time, inclusive.</param>
/// <param name="To">The latest time, inclusive.</param>
/// <param name="CorrelationId">The exact correlation id.</param>
public sealed record AuditFilter(
    string? Actor = null,
    string? Action = null,
    string? TargetType = null,
    Guid? TargetId = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    string? CorrelationId = null);
