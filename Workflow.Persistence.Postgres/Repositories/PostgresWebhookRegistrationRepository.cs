// <copyright file="PostgresWebhookRegistrationRepository.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Repositories;

using LanguageExt;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Data;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Postgres.Data;
using Workflow.Persistence.Postgres.Data.Entities;

/// <summary>
/// Postgres <see cref="IWebhookRegistrationRepository"/>, shared by every node on the same database.
/// </summary>
/// <remarks>
/// Nothing is cached: the dispatcher looks a webhook up on each request, so a change made on one node
/// applies to the next request on any other. Ids are case-insensitive.
/// </remarks>
public sealed class PostgresWebhookRegistrationRepository : IWebhookRegistrationRepository
{
    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="PostgresWebhookRegistrationRepository"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    public PostgresWebhookRegistrationRepository(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public async Task<WebhookRegistrationResult> RegisterAsync(WebhookRegistration registration, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(registration);

        // One statement, so two nodes registering the same id can't both succeed. SQL, because linq2db can't
        // name an index on an expression as the conflict.
        await using var db = _factory.Create();
        var inserted = await db.ExecuteAsync(
            """
            INSERT INTO webhook_registrations
                (webhook_id, workflow_def_id, allowed_methods, secret_key, signature_scheme, created_at, enabled)
            VALUES (@id, @workflow, @methods, @secret, @scheme, @created, @enabled)
            ON CONFLICT (lower(webhook_id)) DO NOTHING
            """,
            ct,
            new DataParameter("id", registration.WebhookId, DataType.Text),
            new DataParameter("workflow", registration.WorkflowDefinitionId),
            new DataParameter("methods", registration.AllowedMethods.ToArray()),
            new DataParameter("secret", OrNull(registration.SecretKey), DataType.Text),
            new DataParameter("scheme", OrNull(registration.SignatureScheme), DataType.Text),
            new DataParameter("created", registration.CreatedAt.ToUniversalTime()),
            new DataParameter("enabled", registration.Enabled)).ConfigureAwait(false);

        return inserted == 1
            ? WebhookRegistrationResult.Ok(registration)
            : WebhookRegistrationResult.Conflict(registration.WebhookId);
    }

    /// <inheritdoc/>
    public async Task<WebhookRegistrationResult> UpdateAsync(WebhookRegistration registration, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(registration);

        var id = registration.WebhookId;
        await using var db = _factory.Create();
        var updated = await db.WebhookRegistrations
            .Where(w => PostgresFunctions.EqualIgnoringCase(w.WebhookId, id))
            .Set(w => w.WebhookId, id)
            .Set(w => w.WorkflowDefId, registration.WorkflowDefinitionId)
            .Set(w => w.AllowedMethods, registration.AllowedMethods.ToArray())
            .Set(w => w.SecretKey, OrNull(registration.SecretKey))
            .Set(w => w.SignatureScheme, OrNull(registration.SignatureScheme))
            .Set(w => w.CreatedAt, registration.CreatedAt.ToUniversalTime())
            .Set(w => w.Enabled, registration.Enabled)
            .UpdateAsync(token: ct)
            .ConfigureAwait(false);

        return updated == 1
            ? WebhookRegistrationResult.Ok(registration)
            : WebhookRegistrationResult.NotFound(registration.WebhookId);
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteAsync(string webhookId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.WebhookRegistrations
            .Where(w => PostgresFunctions.EqualIgnoringCase(w.WebhookId, webhookId))
            .DeleteAsync(token: ct)
            .ConfigureAwait(false) == 1;
    }

    /// <inheritdoc/>
    public async Task<WebhookRegistration?> GetAsync(string webhookId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var row = await db.WebhookRegistrations
            .FirstOrDefaultAsync(w => PostgresFunctions.EqualIgnoringCase(w.WebhookId, webhookId), token: ct)
            .ConfigureAwait(false);
        return row is null ? null : ToRegistration(row);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<WebhookRegistration>> ListAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var rows = await db.WebhookRegistrations
            .OrderBy(w => w.WebhookId.ToLower())
            .ToListAsync(token: ct)
            .ConfigureAwait(false);
        return rows.Select(ToRegistration).ToList();
    }

    private static string? OrNull(Option<string> text) => text.MatchUnsafe(s => s, () => null);

    private static Option<string> OrNone(string? text) => text is null ? Option<string>.None : Option<string>.Some(text);

    private static WebhookRegistration ToRegistration(WebhookRegistrationEntity row) => new(
        WebhookId: row.WebhookId,
        WorkflowDefinitionId: row.WorkflowDefId,
        AllowedMethods: Arr.create(row.AllowedMethods),
        SecretKey: OrNone(row.SecretKey),
        SignatureScheme: OrNone(row.SignatureScheme),
        CreatedAt: row.CreatedAt,
        Enabled: row.Enabled);
}
