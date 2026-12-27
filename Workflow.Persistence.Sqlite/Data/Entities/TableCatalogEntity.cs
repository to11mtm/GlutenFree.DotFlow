// <copyright file="TableCatalogEntity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Data.Entities;

using LinqToDB.Mapping;

/// <summary>Linq2Db entity mapping for the <c>table_catalog</c> table.</summary>
[Table("table_catalog")]
public class TableCatalogEntity
{
    /// <summary>Gets or sets the connection id, case-insensitive.</summary>
    [PrimaryKey(0)]
    [Column("connection_id")]
    [NotNull]
    public string ConnectionId { get; set; } = string.Empty;

    /// <summary>Gets or sets the table name, case-insensitive.</summary>
    [PrimaryKey(1)]
    [Column("table_name")]
    [NotNull]
    public string TableName { get; set; } = string.Empty;

    /// <summary>Gets or sets the schema.</summary>
    [Column("schema_name")]
    [Nullable]
    public string? SchemaName { get; set; }

    /// <summary>Gets or sets the columns as JSON.</summary>
    [Column("columns")]
    [Nullable]
    public string? Columns { get; set; }

    /// <summary>Gets or sets the CLR type of a table from a plugin.</summary>
    [Column("clr_type_name")]
    [Nullable]
    public string? ClrTypeName { get; set; }

    /// <summary>Gets or sets the assembly of that type.</summary>
    [Column("assembly_name")]
    [Nullable]
    public string? AssemblyName { get; set; }
}
