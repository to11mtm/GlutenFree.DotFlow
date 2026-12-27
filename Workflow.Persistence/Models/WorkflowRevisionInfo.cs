// <copyright file="WorkflowRevisionInfo.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Models;

/// <summary>One saved revision of a workflow, without its definition.</summary>
/// <param name="Revision">The revision number, counting from 1.</param>
/// <param name="VersionLabel">The version text the definition had when it was saved.</param>
/// <param name="SavedAt">When it was saved.</param>
/// <param name="SavedBy">Who saved it. Null when unknown, as for workflows from before revisions existed.</param>
public sealed record WorkflowRevisionInfo(int Revision, string VersionLabel, DateTimeOffset SavedAt, string? SavedBy);
