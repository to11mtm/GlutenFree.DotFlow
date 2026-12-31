// <copyright file="SqlServerRelease.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer;

/// <summary>Which SQL Server the database runs on. It decides which SQL is used, and how new tables keep lists of names.</summary>
public enum SqlServerRelease
{
    /// <summary>Ask the server. New tables use its <c>json</c> type for lists of names if it has one.</summary>
    Auto,

    /// <summary>SQL Server 2019. All JSON is kept as text.</summary>
    Sql2019,

    /// <summary>SQL Server 2022. All JSON is kept as text.</summary>
    Sql2022,

    /// <summary>SQL Server 2025. New tables use its <c>json</c> type for lists of names.</summary>
    Sql2025,
}

/// <summary>Reads a <see cref="SqlServerRelease"/> from the configuration.</summary>
public static class SqlServerReleases
{
    /// <summary>Reads a release.</summary>
    /// <param name="text"><c>auto</c>, <c>2019</c>, <c>2022</c>, <c>2025</c>, or nothing for <c>auto</c>.</param>
    /// <returns>The release.</returns>
    public static SqlServerRelease Parse(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        null or "" or "auto" => SqlServerRelease.Auto,
        "2019" => SqlServerRelease.Sql2019,
        "2022" => SqlServerRelease.Sql2022,
        "2025" => SqlServerRelease.Sql2025,
        _ => throw new ArgumentException($"'{text}' is not a SQL Server version that can be chosen. Use auto, 2019, 2022 or 2025.", nameof(text)),
    };
}
