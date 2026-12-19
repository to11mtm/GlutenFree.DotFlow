// <copyright file="PostgresDbConnectionRegistry.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Repositories;

using System.Security.Cryptography;
using LanguageExt;
using Npgsql;
using NpgsqlTypes;
using Workflow.Modules.Database.Abstractions;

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
    private const string Columns = "connection_id, provider_key, connection_string_encrypted, display_name, enabled";

    private readonly string _connectionString;
    private readonly IConnectionStringProtector _protector;

    /// <summary>Initializes a new instance of the <see cref="PostgresDbConnectionRegistry"/> class.</summary>
    /// <param name="connectionString">The Npgsql connection string of the persistence database.</param>
    /// <param name="protector">Encrypts the stored connection strings.</param>
    public PostgresDbConnectionRegistry(string connectionString, IConnectionStringProtector protector)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
    }

    /// <inheritdoc/>
    public async Task<Option<DbConnectionDescriptor>> GetAsync(string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var rows = await QueryAsync("WHERE lower(connection_id) = lower(@id)", ct, Text("id", id)).ConfigureAwait(false);
        return rows.Count == 0 ? Option<DbConnectionDescriptor>.None : Option<DbConnectionDescriptor>.Some(rows[0]);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<DbConnectionDescriptor>> ListAsync(CancellationToken ct = default)
        => await QueryAsync("ORDER BY lower(connection_id)", ct).ConfigureAwait(false);

    /// <inheritdoc/>
    public Task UpsertAsync(DbConnectionDescriptor descriptor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Id);

        return ExecuteAsync(
            $"INSERT INTO db_connections ({Columns}) VALUES (@id, @provider, @cs, @display, @enabled) " +
            "ON CONFLICT (lower(connection_id)) DO UPDATE SET " +
            "connection_id = excluded.connection_id, provider_key = excluded.provider_key, " +
            "connection_string_encrypted = excluded.connection_string_encrypted, " +
            "display_name = excluded.display_name, enabled = excluded.enabled",
            ct,
            Text("id", descriptor.Id),
            Text("provider", descriptor.ProviderKey),
            Text("cs", _protector.Protect(descriptor.ConnectionString ?? string.Empty)),
            Text("display", descriptor.DisplayName),
            new NpgsqlParameter("enabled", descriptor.Enabled));
    }

    /// <inheritdoc/>
    public Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return ExecuteAsync("DELETE FROM db_connections WHERE lower(connection_id) = lower(@id)", ct, Text("id", id));
    }

    private static NpgsqlParameter Text(string name, string? value)
        => new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };

    private async Task<List<DbConnectionDescriptor>> QueryAsync(string filter, CancellationToken ct, params NpgsqlParameter[] parameters)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand($"SELECT {Columns} FROM db_connections {filter}", conn);
        cmd.Parameters.AddRange(parameters);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);

        var rows = new List<DbConnectionDescriptor>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var usable = TryUnprotect(reader.GetString(2), out var plaintext);
            rows.Add(new DbConnectionDescriptor(
                Id: reader.GetString(0),
                ProviderKey: reader.GetString(1),
                ConnectionString: plaintext,
                DisplayName: reader.IsDBNull(3) ? null : reader.GetString(3),
                Enabled: usable && reader.GetBoolean(4)));
        }

        return rows;
    }

    private async Task<bool> ExecuteAsync(string sql, CancellationToken ct, params NpgsqlParameter[] parameters)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddRange(parameters);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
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
