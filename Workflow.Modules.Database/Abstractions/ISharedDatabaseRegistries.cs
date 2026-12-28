// <copyright file="ISharedDatabaseRegistries.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Database.Abstractions;

/// <summary>
/// A persistence provider whose database is shared by every server, and also keeps the named database connections and the table catalog.
/// </summary>
/// <remarks>
/// Not part of <c>IPersistenceProvider</c>, so that the abstraction doesn't depend on the modules; the host calls it once its protector is
/// available. The tables are there after the provider has been initialized.
/// </remarks>
public interface ISharedDatabaseRegistries
{
    /// <summary>Creates the registry of named database connections.</summary>
    /// <param name="protector">Encrypts the stored connection strings.</param>
    /// <returns>The registry.</returns>
    IDbConnectionRegistry CreateDbConnectionRegistry(IConnectionStringProtector protector);

    /// <summary>Creates the catalog of table definitions (Linq Studio).</summary>
    /// <returns>The catalog.</returns>
    IWorkflowTableCatalog CreateTableCatalog();
}
