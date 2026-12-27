// <copyright file="SqlServerDbConnectionRegistry.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Repositories;

using System.Security.Cryptography;
using LanguageExt;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Data;
using Workflow.Modules.Database.Abstractions;
using Workflow.Persistence.SqlServer.Data;
using Workflow.Persistence.SqlServer.Data.Entities;

/// <summary>
/// SQL Server <see cref="IDbConnectionRegistry"/>, shared by every node on the same database. Connection
/// strings are encrypted with the host's <see cref="IConnectionStringProtector"/> before they are stored.
/// </summary>
/// <remarks>
/// Nothing is cached, so a run picks up a connection that was added or changed on another node. The nodes
/// must share their protection keys; a row that can't be decrypted is returned as a <b>disabled</b>
/// connection, so that it doesn't break the listing. Ids are case-insensitive.
/// </remarks>
public sealed class SqlServerDbConnectionRegistry : IDbConnectionRegistry
{
    private readonly WorkflowDataConnectionFactory _factory;
    private readonly IConnectionStringProtector _protector;

    /// <summary>Initializes a new instance of the <see cref="SqlServerDbConnectionRegistry"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    /// <param name="protector">Encrypts the stored connection strings.</param>
    public SqlServerDbConnectionRegistry(WorkflowDataConnectionFactory factory, IConnectionStringProtector protector)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
    }

    /// <inheritdoc/>
    public async Task<Option<DbConnectionDescriptor>> GetAsync(string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!KeyText.IsPossible(id))
        {
            return Option<DbConnectionDescriptor>.None;
        }

        var key = KeyText.IgnoringCase(id);
        return await _factory.RunAsync(
            async db =>
            {
                var row = await db.DbConnections
                    .FirstOrDefaultAsync(c => c.ConnectionKey == key, token: ct)
                    .ConfigureAwait(false);
                return row is null ? Option<DbConnectionDescriptor>.None : Option<DbConnectionDescriptor>.Some(ToDescriptor(row));
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<DbConnectionDescriptor>> ListAsync(CancellationToken ct = default)
    {
        return await _factory.RunAsync(
            async db =>
            {
                var rows = await db.DbConnections
                    .OrderBy(c => c.ConnectionKey)
                    .ToListAsync(token: ct)
                    .ConfigureAwait(false);
                return rows.Select(ToDescriptor).ToList();
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task UpsertAsync(DbConnectionDescriptor descriptor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Id);
        KeyText.Require(descriptor.Id, "connection id");

        var key = KeyText.IgnoringCase(descriptor.Id);
        var encrypted = _protector.Protect(descriptor.ConnectionString ?? string.Empty);
        await _factory.RunAsync(
            db => db.DbConnections
                .Merge(MergeHint.OneAtATime)
                .Using(db.SelectQuery(() => new DbConnectionEntity
                {
                    ConnectionKey = key,
                    ConnectionId = descriptor.Id,
                    ProviderKey = descriptor.ProviderKey,
                    ConnectionStringEncrypted = encrypted,
                    DisplayName = descriptor.DisplayName,
                    Enabled = descriptor.Enabled,
                }))
                .OnTargetKey()
                .InsertWhenNotMatched()
                .UpdateWhenMatched()
                .MergeAsync(ct),
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!KeyText.IsPossible(id))
        {
            return false;
        }

        var key = KeyText.IgnoringCase(id);
        return await _factory.RunAsync(
            async db =>
            {
                return await db.DbConnections
                    .Where(c => c.ConnectionKey == key)
                    .DeleteAsync(token: ct)
                    .ConfigureAwait(false) == 1;
            },
            ct).ConfigureAwait(false);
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
