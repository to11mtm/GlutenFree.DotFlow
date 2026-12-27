// <copyright file="ExecutionOwnerEntity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Data.Entities;

using LinqToDB.Mapping;

/// <summary>Who has a run, enough to delete a parked run's row with it. The rest is <c>SqliteExecutionOwnershipStore</c>'s.</summary>
[Table("execution_ownership")]
public class ExecutionOwnerEntity
{
    /// <summary>Gets or sets the run.</summary>
    [Column("execution_id")]
    [NotNull]
    public string ExecutionId { get; set; } = string.Empty;

    /// <summary>Gets or sets the owner.</summary>
    [Column("owner")]
    [NotNull]
    public string Owner { get; set; } = string.Empty;
}
