// <copyright file="ServiceCollectionExtensions.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer;

using Microsoft.Extensions.DependencyInjection;
using Workflow.Persistence.Abstractions;

/// <summary>
/// DI registration helpers for the SQL Server persistence provider.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the SQL Server persistence provider.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">The connection string.</param>
    /// <param name="release">Which SQL Server it is.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddSqlServerPersistence(
        this IServiceCollection services,
        string connectionString,
        SqlServerRelease release = SqlServerRelease.Auto)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var provider = new SqlServerPersistenceProvider(connectionString, release);
        services.AddSingleton<IPersistenceProvider>(provider);
        services.AddSingleton(provider);
        services.AddSingleton(provider.Workflows);
        services.AddSingleton(provider.ExecutionHistory);
        services.AddSingleton(provider.Variables);
        return services;
    }
}
