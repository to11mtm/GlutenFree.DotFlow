// <copyright file="SystemViews.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data.Entities;

using LinqToDB.Mapping;

/// <summary>A row of <c>sys.databases</c>: the settings of a database.</summary>
[Table("databases", Schema = "sys")]
internal sealed class SystemDatabase
{
    /// <summary>Gets or sets the name.</summary>
    [Column("name")]
    [NotNull]
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether reads see the last committed version instead of waiting.</summary>
    [Column("is_read_committed_snapshot_on")]
    public bool ReadsSnapshots { get; set; }
}

/// <summary>A row of <c>sys.types</c>: a type that columns can have.</summary>
[Table("types", Schema = "sys")]
internal sealed class SystemType
{
    /// <summary>Gets or sets the name.</summary>
    [Column("name")]
    [NotNull]
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether somebody made it.</summary>
    [Column("is_user_defined")]
    public bool IsUserDefined { get; set; }
}
