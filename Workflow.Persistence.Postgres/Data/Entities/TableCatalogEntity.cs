// <copyright file="TableCatalogEntity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Data.Entities;

using LinqToDB;
using LinqToDB.Mapping;

/// <summary>Linq2Db entity mapping for the <c>table_catalog</c> table. Its unique index is on the lower case of the first two columns.</summary>
[Table("table_catalog")]
public class TableCatalogEntity
{
    /// <summary>Gets or sets the connection id, case-insensitive.</summary>
    [Column("connection_id")]
    [NotNull]
    public string ConnectionId { get; set; } = string.Empty;

    /// <summary>Gets or sets the table name, case-insensitive.</summary>
    [Column("table_name")]
    [NotNull]
    public string TableName { get; set; } = string.Empty;

    /// <summary>Gets or sets the schema.</summary>
    [Column("schema_name")]
    [Nullable]
    public string? SchemaName { get; set; }

    /// <summary>Gets or sets the columns as JSON.</summary>
    [Column("columns", DataType = DataType.BinaryJson)]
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
