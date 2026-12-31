// <copyright file="DefaultDbProviderRegistry.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Database.Providers;

using System;
using System.Collections.Generic;
using LinqToDB;
using Workflow.Modules.Database.Abstractions;

/// <summary>
/// 🗂️ Default provider registry — Postgres + SQLite (D5), SQL Server (2.4.a.P3), plus Oracle for the database module
/// family (2.4.a.P4 — modules only; DotFlow's own persistence never runs on Oracle)~ ✨.
/// </summary>
/// <remarks>
/// <para>
/// Mappings:
/// <list type="bullet">
///   <item><description><c>"postgres"</c> → <see cref="ProviderName.PostgreSQL15"/></description></item>
///   <item><description><c>"sqlite"</c> → <see cref="ProviderName.SQLiteMS"/> (Microsoft.Data.Sqlite)</description></item>
///   <item><description><c>"oracle"</c> → <see cref="ProviderName.OracleManaged"/> (Oracle.ManagedDataAccess)</description></item>
///   <item><description><c>"sqlserver"</c> → SQL Server of any version (Microsoft.Data.SqlClient); linq2db asks the server</description></item>
///   <item><description><c>"sqlserver-2019"</c>, <c>"-2022"</c>, <c>"-2025"</c> → that version, without asking</description></item>
/// </list>
/// </para>
/// <para>
/// CopilotNote: Phase 2.4.a.0 — MySQL ("mysql" → MySql80) lands with the rest of 2.4.a.P3. Plugins wanting exotic providers DI-replace <see cref="IDbProviderRegistry"/>
/// entirely (D6) — don't add a mutable registration API here, replacement is the extension point~ 🌸.
/// </para>
/// </remarks>
public sealed class DefaultDbProviderRegistry : IDbProviderRegistry
{
    /// <summary>
    /// Case-insensitive provider-key → linq2db ProviderName map. 🔑.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> Mappings =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["postgres"] = ProviderName.PostgreSQL15,
            ["sqlite"] = ProviderName.SQLiteMS,
            ["oracle"] = ProviderName.OracleManaged,
            ["sqlserver"] = ProviderName.SqlServer,
            ["sqlserver-2019"] = ProviderName.SqlServer2019,
            ["sqlserver-2022"] = ProviderName.SqlServer2022,
            ["sqlserver-2025"] = ProviderName.SqlServer2025,
        };

    /// <inheritdoc/>
    public IReadOnlyCollection<string> KnownProviders => Mappings.Keys.ToList();

    /// <inheritdoc/>
    public string ResolveLinq2DbProvider(string moduleProviderKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleProviderKey);

        return Mappings.TryGetValue(moduleProviderKey, out var linq2DbProvider)
            ? linq2DbProvider
            : throw new UnknownProviderException(moduleProviderKey);
    }
}

