// <copyright file="RunWaitEntity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Data.Entities;

using LinqToDB.Mapping;

/// <summary>The key of a <c>run_waits</c> row, enough to delete it with its run. The rest is <c>SqliteRunWaitStore</c>'s.</summary>
[Table("run_waits")]
public class RunWaitEntity
{
    /// <summary>Gets or sets the run.</summary>
    [Column("execution_id")]
    [NotNull]
    public string ExecutionId { get; set; } = string.Empty;
}
