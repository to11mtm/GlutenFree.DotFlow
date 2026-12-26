// <copyright file="PostgresDbConnectionRegistry.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Repositories;

using System.Security.Cryptography;
using LanguageExt;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Data;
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

        // SQL, because linq2db can't name an index on an expression as the conflict.
        await using var db = _factory.Create();
        await db.ExecuteAsync(
            """
            INSERT INTO db_connections (connection_id, provider_key, connection_string_encrypted, display_name, enabled)
            VALUES (@id, @provider, @connection, @display, @enabled)
            ON CONFLICT (lower(connection_id)) DO UPDATE SET
                connection_id = excluded.connection_id,
                provider_key = excluded.provider_key,
                connection_string_encrypted = excluded.connection_string_encrypted,
                display_name = excluded.display_name,
                enabled = excluded.enabled
            """,
            ct,
            new DataParameter("id", descriptor.Id, DataType.Text),
            new DataParameter("provider", descriptor.ProviderKey, DataType.Text),
            new DataParameter("connection", _protector.Protect(descriptor.ConnectionString ?? string.Empty), DataType.Text),
            new DataParameter("display", descriptor.DisplayName, DataType.Text),
            new DataParameter("enabled", descriptor.Enabled)).ConfigureAwait(false);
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
