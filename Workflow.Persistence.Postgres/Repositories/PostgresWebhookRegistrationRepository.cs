// <copyright file="PostgresWebhookRegistrationRepository.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Repositories;

using LanguageExt;
using Npgsql;
using NpgsqlTypes;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;

/// <summary>
/// Postgres <see cref="IWebhookRegistrationRepository"/>, shared by every node on the same database.
/// </summary>
/// <remarks>
/// Nothing is cached: the dispatcher looks a webhook up on each request, so a change made on one node
/// applies to the next request on any other. Ids are case-insensitive.
/// </remarks>
public sealed class PostgresWebhookRegistrationRepository : IWebhookRegistrationRepository
{
    private const string Columns =
        "webhook_id, workflow_def_id, allowed_methods, secret_key, signature_scheme, created_at, enabled";

    private readonly string _connectionString;

    /// <summary>Initializes a new instance of the <see cref="PostgresWebhookRegistrationRepository"/> class.</summary>
    /// <param name="connectionString">The Npgsql connection string.</param>
    public PostgresWebhookRegistrationRepository(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    /// <inheritdoc/>
    public async Task<WebhookRegistrationResult> RegisterAsync(WebhookRegistration registration, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(registration);

        // One statement, so two nodes registering the same id can't both succeed.
        var inserted = await ExecuteAsync(
            $"INSERT INTO webhook_registrations ({Columns}) " +
            "VALUES (@id, @wf, @methods, @secret, @scheme, @created, @enabled) " +
            "ON CONFLICT (lower(webhook_id)) DO NOTHING",
            ct,
            ToParameters(registration)).ConfigureAwait(false);

        return inserted
            ? WebhookRegistrationResult.Ok(registration)
            : WebhookRegistrationResult.Conflict(registration.WebhookId);
    }

    /// <inheritdoc/>
    public async Task<WebhookRegistrationResult> UpdateAsync(WebhookRegistration registration, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(registration);

        var updated = await ExecuteAsync(
            "UPDATE webhook_registrations SET webhook_id = @id, workflow_def_id = @wf, allowed_methods = @methods, " +
            "secret_key = @secret, signature_scheme = @scheme, created_at = @created, enabled = @enabled " +
            "WHERE lower(webhook_id) = lower(@id)",
            ct,
            ToParameters(registration)).ConfigureAwait(false);

        return updated
            ? WebhookRegistrationResult.Ok(registration)
            : WebhookRegistrationResult.NotFound(registration.WebhookId);
    }

    /// <inheritdoc/>
    public Task<bool> DeleteAsync(string webhookId, CancellationToken ct = default)
        => ExecuteAsync(
            "DELETE FROM webhook_registrations WHERE lower(webhook_id) = lower(@id)",
            ct,
            Text("id", webhookId));

    /// <inheritdoc/>
    public async Task<WebhookRegistration?> GetAsync(string webhookId, CancellationToken ct = default)
    {
        var rows = await QueryAsync("WHERE lower(webhook_id) = lower(@id)", ct, Text("id", webhookId)).ConfigureAwait(false);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<WebhookRegistration>> ListAsync(CancellationToken ct = default)
        => await QueryAsync("ORDER BY lower(webhook_id)", ct).ConfigureAwait(false);

    private static NpgsqlParameter Text(string name, string? value)
        => new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };

    private static NpgsqlParameter[] ToParameters(WebhookRegistration registration) =>
    [
        Text("id", registration.WebhookId),
        new("wf", registration.WorkflowDefinitionId),
        new("methods", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = registration.AllowedMethods.ToArray() },
        Text("secret", registration.SecretKey.MatchUnsafe(s => s, () => null)),
        Text("scheme", registration.SignatureScheme.MatchUnsafe(s => s, () => null)),
        new("created", NpgsqlDbType.TimestampTz) { Value = registration.CreatedAt.ToUniversalTime() },
        new("enabled", registration.Enabled),
    ];

    private static Option<string> ReadOption(NpgsqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? Option<string>.None : Option<string>.Some(reader.GetString(ordinal));

    private async Task<List<WebhookRegistration>> QueryAsync(string filter, CancellationToken ct, params NpgsqlParameter[] parameters)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand($"SELECT {Columns} FROM webhook_registrations {filter}", conn);
        cmd.Parameters.AddRange(parameters);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);

        var rows = new List<WebhookRegistration>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new WebhookRegistration(
                WebhookId: reader.GetString(0),
                WorkflowDefinitionId: reader.GetGuid(1),
                AllowedMethods: Arr.create(reader.GetFieldValue<string[]>(2)),
                SecretKey: ReadOption(reader, 3),
                SignatureScheme: ReadOption(reader, 4),
                CreatedAt: reader.GetFieldValue<DateTimeOffset>(5),
                Enabled: reader.GetBoolean(6)));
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
}
