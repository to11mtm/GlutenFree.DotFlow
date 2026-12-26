// <copyright file="ChangeContext.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Models;

/// <summary>Who makes a change, for the audit log and the revision list.</summary>
/// <param name="Actor">The caller. Null when unknown.</param>
/// <param name="ActorVerified">False when the caller only claimed the name, because it didn't sign in.</param>
/// <param name="CorrelationId">The caller's own reference, if it sent one. Never interpreted.</param>
public sealed record ChangeContext(string? Actor, bool ActorVerified, string? CorrelationId = null)
{
    /// <summary>Gets the context of a change nobody is named for.</summary>
    public static ChangeContext Unknown { get; } = new(null, false);
}
