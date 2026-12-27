// <copyright file="RunWaitEntity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Data.Entities;

using LinqToDB.Mapping;

/// <summary>The key of a <c>run_waits</c> row, enough to delete it with its run. The rest is <c>PostgresRunWaitStore</c>'s.</summary>
[Table("run_waits")]
public class RunWaitEntity
{
    /// <summary>Gets or sets the run.</summary>
    [Column("execution_id")]
    [NotNull]
    public Guid ExecutionId { get; set; }
}
