// <copyright file="PostgresDbConnectionRegistry.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Repositories;

using System.Security.Cryptography;
using LanguageExt;
using LinqToDB;
using LinqToDB.Async;
using Workflow.Modules.Database.Abstractions;
using Workflow.Persistence.Postgres.Data;
using Workflow.Persistence.Postgres.Data.Entities;

/// <summary>
/// Postgres <see cref="IDbConnectionRegistry"/>, shared by every node on the same database. Connection
/// strings are encrypted with the host's <see cref="IConnectionStringProtector"/> before they are stored.
/// </summary>
/// <remarks>
/// Nothing is cached, so a run picks up a connection that was added or changed on another node. The nodes
/// must share their protection keys; a row that can't be decrypted is returned as a <b>disabled</b>
/// connection, so that it doesn't break the listing. Ids are case-insensitive.
/// </remarks>
public sealed class PostgresDbConnectionRegistry : IDbConnectionRegistry
{
    private readonly WorkflowDataConnectionFactory _factory;
    private readonly IConnectionStringProtector _protector;

    /// <summary>Initializes a new instance of the <see cref="PostgresDbConnectionRegistry"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    /// <param name="protector">Encrypts the stored connection strings.</param>
    public PostgresDbConnectionRegistry(WorkflowDataConnectionFactory factory, IConnectionStringProtector protector)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
    }

    /// <inheritdoc/>
    public async Task<Option<DbConnectionDescriptor>> GetAsync(string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await using var db = _factory.Create();
        var row = await db.DbConnections
            .FirstOrDefaultAsync(c => PostgresFunctions.EqualIgnoringCase(c.ConnectionId, id), token: ct)
            .ConfigureAwait(false);
        return row is null ? Option<DbConnectionDescriptor>.None : Option<DbConnectionDescriptor>.Some(ToDescriptor(row));
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<DbConnectionDescriptor>> ListAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var rows = await db.DbConnections
            .OrderBy(c => c.ConnectionId.ToLower())
            .ToListAsync(token: ct)
            .ConfigureAwait(false);
        return rows.Select(ToDescriptor).ToList();
    }

    /// <inheritdoc/>
    public async Task UpsertAsync(DbConnectionDescriptor descriptor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Id);

        var row = new DbConnectionEntity
        {
            ConnectionId = descriptor.Id,
            ProviderKey = descriptor.ProviderKey,
            ConnectionStringEncrypted = _protector.Protect(descriptor.ConnectionString ?? string.Empty),
            DisplayName = descriptor.DisplayName,
            Enabled = descriptor.Enabled,
        };
        await using var db = _factory.Create();
        await UniqueIndex.UpdateOrInsertAsync(
            () => db.DbConnections
                .Where(c => PostgresFunctions.EqualIgnoringCase(c.ConnectionId, row.ConnectionId))
                .Set(c => c.ConnectionId, row.ConnectionId)
                .Set(c => c.ProviderKey, row.ProviderKey)
                .Set(c => c.ConnectionStringEncrypted, row.ConnectionStringEncrypted)
                .Set(c => c.DisplayName, row.DisplayName)
                .Set(c => c.Enabled, row.Enabled)
                .UpdateAsync(token: ct),
            () => db.InsertAsync(row, token: ct)).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        await using var db = _factory.Create();
        return await db.DbConnections
            .Where(c => PostgresFunctions.EqualIgnoringCase(c.ConnectionId, id))
            .DeleteAsync(token: ct)
            .ConfigureAwait(false) == 1;
    }

    private DbConnectionDescriptor ToDescriptor(DbConnectionEntity row)
    {
        var usable = TryUnprotect(row.ConnectionStringEncrypted, out var plaintext);
        return new DbConnectionDescriptor(
            Id: row.ConnectionId,
            ProviderKey: row.ProviderKey,
            ConnectionString: plaintext,
            DisplayName: row.DisplayName,
            Enabled: usable && row.Enabled);
    }

    private bool TryUnprotect(string stored, out string plaintext)
    {
        try
        {
            plaintext = _protector.Unprotect(stored);
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            plaintext = string.Empty;
            return false;
        }
    }
}
