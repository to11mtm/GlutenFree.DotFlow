// <copyright file="JsonColumnType.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Migrations;

/// <summary>The type that migrations give to columns with lists of names in JSON.</summary>
/// <param name="Sql">The type, as in <c>CREATE TABLE</c>.</param>
/// <remarks>
/// A database keeps what it was created with, also when the server is upgraded. The stores write and read text and work with both.
/// </remarks>
public sealed record JsonColumnType(string Sql)
{
    /// <summary>Gets the type for servers without a type for JSON.</summary>
    public static JsonColumnType Text { get; } = new("NVARCHAR(MAX) COLLATE Latin1_General_100_BIN2");

    /// <summary>Gets the server's own type.</summary>
    public static JsonColumnType Native { get; } = new("JSON");
}
