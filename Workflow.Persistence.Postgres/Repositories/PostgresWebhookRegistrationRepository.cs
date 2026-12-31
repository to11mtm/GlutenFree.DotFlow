// <copyright file="PostgresWebhookRegistrationRepository.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Postgres.Repositories;

using LanguageExt;
using LinqToDB;
using LinqToDB.Async;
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

        // Two nodes registering the same id can't both succeed: the index refuses one that finds no row, but isn't the first either. The rows come
        // from a list, because linq2db ignores the condition of an insert from SelectQuery.
        await using var db = _factory.Create();
        var inserted = await UniqueIndex.TryInsertAsync(() => new[] { registration.WebhookId }
            .AsQueryable(db, ids => ids.Parameterize())
            .Where(id => !db.WebhookRegistrations.Any(w => PostgresFunctions.EqualIgnoringCase(w.WebhookId, id)))
            .Into(db.WebhookRegistrations)
            .Value(w => w.WebhookId, id => id)
            .Value(w => w.WorkflowDefId, registration.WorkflowDefinitionId)
            .Value(w => w.AllowedMethods, registration.AllowedMethods.ToArray())
            .Value(w => w.SecretKey, OrNull(registration.SecretKey))
            .Value(w => w.SignatureScheme, OrNull(registration.SignatureScheme))
            .Value(w => w.CreatedAt, registration.CreatedAt.ToUniversalTime())
            .Value(w => w.Enabled, registration.Enabled)
            .InsertAsync(ct)).ConfigureAwait(false);

        return inserted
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
