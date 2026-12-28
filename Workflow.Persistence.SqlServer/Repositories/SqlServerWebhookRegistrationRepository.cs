// <copyright file="SqlServerWebhookRegistrationRepository.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Repositories;

using System.Text.Json;
using LanguageExt;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Data;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.SqlServer.Data;
using Workflow.Persistence.SqlServer.Data.Entities;

/// <summary>
/// SQL Server <see cref="IWebhookRegistrationRepository"/>, shared by every node on the same database.
/// </summary>
/// <remarks>
/// Nothing is cached: the dispatcher looks a webhook up on each request, so a change made on one node
/// applies to the next request on any other. Ids are case-insensitive.
/// </remarks>
public sealed class SqlServerWebhookRegistrationRepository : IWebhookRegistrationRepository
{
    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="SqlServerWebhookRegistrationRepository"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    public SqlServerWebhookRegistrationRepository(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public async Task<WebhookRegistrationResult> RegisterAsync(WebhookRegistration registration, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(registration);

        KeyText.Require(registration.WebhookId, "webhook id");
        var row = ToEntity(registration);
        var inserted = await _factory.RunAsync(
            db => db.WebhookRegistrations // one statement, so two servers registering the same id can't both succeed
                .Merge(MergeHint.OneAtATime)
                .Using(db.SelectQuery(() => new WebhookRegistrationEntity
                {
                    WebhookKey = row.WebhookKey,
                    WebhookId = row.WebhookId,
                    WorkflowDefId = row.WorkflowDefId,
                    AllowedMethods = row.AllowedMethods,
                    SecretKey = row.SecretKey,
                    SignatureScheme = row.SignatureScheme,
                    CreatedAt = row.CreatedAt,
                    Enabled = row.Enabled,
                }))
                .OnTargetKey()
                .InsertWhenNotMatched()
                .MergeAsync(ct),
            ct).ConfigureAwait(false);

        return inserted == 1
            ? WebhookRegistrationResult.Ok(registration)
            : WebhookRegistrationResult.Conflict(registration.WebhookId);
    }

    /// <inheritdoc/>
    public async Task<WebhookRegistrationResult> UpdateAsync(WebhookRegistration registration, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(registration);

        KeyText.Require(registration.WebhookId, "webhook id");
        var id = registration.WebhookId;
        var key = KeyText.IgnoringCase(id);
        return await _factory.RunAsync(
            async db =>
            {
                var updated = await db.WebhookRegistrations
                    .Where(w => w.WebhookKey == key)
                    .Set(w => w.WebhookId, id)
                    .Set(w => w.WorkflowDefId, registration.WorkflowDefinitionId)
                    .Set(w => w.AllowedMethods, JsonSerializer.Serialize(registration.AllowedMethods.ToArray()))
                    .Set(w => w.SecretKey, OrNull(registration.SecretKey))
                    .Set(w => w.SignatureScheme, OrNull(registration.SignatureScheme))
                    .Set(w => w.CreatedAt, registration.CreatedAt.ToUniversalTime())
                    .Set(w => w.Enabled, registration.Enabled)
                    .UpdateAsync(token: ct)
                    .ConfigureAwait(false);

                return updated == 1
                    ? WebhookRegistrationResult.Ok(registration)
                    : WebhookRegistrationResult.NotFound(registration.WebhookId);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteAsync(string webhookId, CancellationToken ct = default)
    {
        if (!KeyText.IsPossible(webhookId))
        {
            return false;
        }

        var key = KeyText.IgnoringCase(webhookId);
        return await _factory.RunAsync(
            async db =>
            {
                return await db.WebhookRegistrations
                    .Where(w => w.WebhookKey == key)
                    .DeleteAsync(token: ct)
                    .ConfigureAwait(false) == 1;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<WebhookRegistration?> GetAsync(string webhookId, CancellationToken ct = default)
    {
        if (!KeyText.IsPossible(webhookId))
        {
            return null;
        }

        var key = KeyText.IgnoringCase(webhookId);
        return await _factory.RunAsync(
            async db =>
            {
                var row = await db.WebhookRegistrations
                    .FirstOrDefaultAsync(w => w.WebhookKey == key, token: ct)
                    .ConfigureAwait(false);
                return row is null ? null : ToRegistration(row);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<WebhookRegistration>> ListAsync(CancellationToken ct = default)
    {
        return await _factory.RunAsync(
            async db =>
            {
                var rows = await db.WebhookRegistrations
                    .OrderBy(w => w.WebhookKey)
                    .ToListAsync(token: ct)
                    .ConfigureAwait(false);
                return rows.Select(ToRegistration).ToList();
            },
            ct).ConfigureAwait(false);
    }

    private static string? OrNull(Option<string> text) => text.MatchUnsafe(s => s, () => null);

    private static Option<string> OrNone(string? text) => text is null ? Option<string>.None : Option<string>.Some(text);

    private static WebhookRegistrationEntity ToEntity(WebhookRegistration registration) => new()
    {
        WebhookKey = KeyText.IgnoringCase(registration.WebhookId),
        WebhookId = registration.WebhookId,
        WorkflowDefId = registration.WorkflowDefinitionId,
        AllowedMethods = JsonSerializer.Serialize(registration.AllowedMethods.ToArray()),
        SecretKey = OrNull(registration.SecretKey),
        SignatureScheme = OrNull(registration.SignatureScheme),
        CreatedAt = registration.CreatedAt.ToUniversalTime(),
        Enabled = registration.Enabled,
    };

    private static WebhookRegistration ToRegistration(WebhookRegistrationEntity row) => new(
        WebhookId: row.WebhookId,
        WorkflowDefinitionId: row.WorkflowDefId,
        AllowedMethods: Arr.create(JsonSerializer.Deserialize<string[]>(row.AllowedMethods)!),
        SecretKey: OrNone(row.SecretKey),
        SignatureScheme: OrNone(row.SignatureScheme),
        CreatedAt: row.CreatedAt,
        Enabled: row.Enabled);
}
