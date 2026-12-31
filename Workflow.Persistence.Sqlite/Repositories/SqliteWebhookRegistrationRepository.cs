// <copyright file="SqliteWebhookRegistrationRepository.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

using LinqToDB.Async;

namespace Workflow.Persistence.Sqlite.Repositories;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LinqToDB;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Sqlite.Data;
using Workflow.Persistence.Sqlite.Data.Entities;
using LanguageExt;

/// <summary>
///  Phase 2.3.9 — SQLite-backed implementation of <see cref="IWebhookRegistrationRepository"/>~ ✨.
/// </summary>
/// <remarks>
/// <para>
/// Webhook registrations survive host restarts when SQLite is configured with a file-based
/// connection string. In-memory databases (<c>Cache=Shared;Mode=Memory</c>) are supported for testing~
/// </para>
/// <para>
/// Ids ignore case through the <c>NOCASE</c> collation of their column. For ids from before that, which may
/// differ only in case, an exact match wins; see <see cref="CaseTwins"/>.
/// </para>
/// </remarks>
public sealed class SqliteWebhookRegistrationRepository : IWebhookRegistrationRepository
{
    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>
    /// Initialises a new <see cref="SqliteWebhookRegistrationRepository"/>~ .
    /// </summary>
    /// <param name="factory">Data connection factory shared with other SQLite repositories.</param>
    public SqliteWebhookRegistrationRepository(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc />
    public async Task<WebhookRegistrationResult> RegisterAsync(
        WebhookRegistration registration,
        CancellationToken ct = default)
    {
        // One statement, so of two registrations of one id at the same time, one is a conflict and none an error.
        var entity = ToEntity(registration);
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        var inserted = await db.WebhookRegistrations
            .InsertOrUpdateAsync(
                () => new WebhookRegistrationEntity
                {
                    WebhookId = entity.WebhookId,
                    CaseTwin = 0,
                    WorkflowDefId = entity.WorkflowDefId,
                    AllowedMethods = entity.AllowedMethods,
                    SecretKey = entity.SecretKey,
                    SignatureScheme = entity.SignatureScheme,
                    CreatedAt = entity.CreatedAt,
                    Enabled = entity.Enabled,
                },
                null,
                ct)
            .ConfigureAwait(false);

        return inserted == 1
            ? WebhookRegistrationResult.Ok(registration)
            : WebhookRegistrationResult.Conflict(registration.WebhookId);
    }

    /// <inheritdoc />
    public async Task<WebhookRegistrationResult> UpdateAsync(
        WebhookRegistration registration,
        CancellationToken ct = default)
    {
        var entity = ToEntity(registration);
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        var rows = await RowsAsync(db, entity.WebhookId, ct).ConfigureAwait(false);
        var existing = CaseTwins.Pick(rows, w => w.WebhookId, entity.WebhookId);
        if (existing is null)
        {
            return WebhookRegistrationResult.NotFound(registration.WebhookId);
        }

        await db.WebhookRegistrations
            .Where(w => w.WebhookId == existing.WebhookId && w.CaseTwin == existing.CaseTwin)
            .Set(w => w.WebhookId, entity.WebhookId) // the key too: its casing may have changed
            .Set(w => w.WorkflowDefId, entity.WorkflowDefId)
            .Set(w => w.AllowedMethods, entity.AllowedMethods)
            .Set(w => w.SecretKey, entity.SecretKey)
            .Set(w => w.SignatureScheme, entity.SignatureScheme)
            .Set(w => w.CreatedAt, entity.CreatedAt)
            .Set(w => w.Enabled, entity.Enabled)
            .UpdateAsync(token: ct)
            .ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return WebhookRegistrationResult.Ok(registration);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(string webhookId, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        var rows = await RowsAsync(db, webhookId, ct).ConfigureAwait(false);
        var existing = CaseTwins.Pick(rows, w => w.WebhookId, webhookId);
        if (existing is null)
        {
            return false;
        }

        await db.WebhookRegistrations
            .Where(w => w.WebhookId == webhookId && w.CaseTwin == existing.CaseTwin)
            .DeleteAsync(token: ct)
            .ConfigureAwait(false);

        // If a twin is left, one has to have 0, or a new row could get the same id.
        if (existing.CaseTwin == 0 && rows.Count > 1)
        {
            var next = rows.Where(w => w.CaseTwin > 0).Min(w => w.CaseTwin);
            await db.WebhookRegistrations
                .Where(w => w.WebhookId == webhookId && w.CaseTwin == next)
                .Set(w => w.CaseTwin, 0)
                .UpdateAsync(token: ct)
                .ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task<WebhookRegistration?> GetAsync(string webhookId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var rows = await RowsAsync(db, webhookId, ct).ConfigureAwait(false);
        var entity = CaseTwins.Pick(rows, w => w.WebhookId, webhookId);
        return entity is null ? null : ToDomain(entity);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<WebhookRegistration>> ListAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var entities = await db.WebhookRegistrations
            .ToListAsync(token: ct)
            .ConfigureAwait(false);
        return entities.Select(ToDomain).ToList();
    }

    private static Task<List<WebhookRegistrationEntity>> RowsAsync(WorkflowDataConnection db, string id, CancellationToken ct)
        => db.WebhookRegistrations.Where(w => w.WebhookId == id).ToListAsync(token: ct);

    // ── Mapping helpers ────────────────────────────────────────────────────────────

    private static WebhookRegistrationEntity ToEntity(WebhookRegistration reg) =>
        new WebhookRegistrationEntity
        {
            WebhookId = reg.WebhookId,
            WorkflowDefId = reg.WorkflowDefinitionId.ToString(),
            AllowedMethods = JsonSerializer.Serialize(reg.AllowedMethods.ToArray()),
            // CopilotNote: Use MatchUnsafe — the None branch returns C# null, which is valid for
            // nullable SQL columns but would throw ResultIsNullException with plain Match~
            SecretKey = reg.SecretKey.MatchUnsafe(s => s, () => null),
            SignatureScheme = reg.SignatureScheme.MatchUnsafe(s => s, () => null),
            CreatedAt = reg.CreatedAt.ToString("O"),
            Enabled = reg.Enabled ? 1 : 0,
        };

    private static WebhookRegistration ToDomain(WebhookRegistrationEntity entity)
    {
        var methods = JsonSerializer.Deserialize<string[]>(entity.AllowedMethods)
            ?? Array.Empty<string>();

        return new WebhookRegistration(
            WebhookId: entity.WebhookId,
            WorkflowDefinitionId: Guid.Parse(entity.WorkflowDefId),
            AllowedMethods: Arr.create(methods),
            SecretKey: entity.SecretKey is not null
                ? Option<string>.Some(entity.SecretKey)
                : Option<string>.None,
            SignatureScheme: entity.SignatureScheme is not null
                ? Option<string>.Some(entity.SignatureScheme)
                : Option<string>.None,
            CreatedAt: DateTimeOffset.Parse(
                entity.CreatedAt,
                null,
                System.Globalization.DateTimeStyles.RoundtripKind),
            Enabled: entity.Enabled != 0);
    }
}

