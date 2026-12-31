// <copyright file="SqliteDbConnectionRegistry.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

using LinqToDB.Async;

namespace Workflow.Persistence.Sqlite.Repositories;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LanguageExt;
using LinqToDB;
using Workflow.Modules.Database.Abstractions;
using Workflow.Persistence.Sqlite.Data;
using Workflow.Persistence.Sqlite.Data.Entities;

/// <summary>
/// 📇 Phase 2.4.a.5 — SQLite-backed <see cref="IDbConnectionRegistry"/>~ ✨.
/// Named connections survive host restarts; connection strings are encrypted at rest via the
/// host-supplied <see cref="IConnectionStringProtector"/>~ 🔒.
/// </summary>
/// <remarks>
/// CopilotNote: Mirrors <c>SqliteWebhookRegistrationRepository</c> (2.3.9). Lives here (not in
/// Workflow.Modules.Database) because it needs the linq2db/migration infra — and to keep
/// <c>IPersistenceProvider</c> free of a modules-layer dependency. Ids ignore case
/// through the <c>NOCASE</c> collation of their column. For ids from before that, which may differ only in
/// case, an exact match wins; see <see cref="CaseTwins"/>.
/// </remarks>
public sealed class SqliteDbConnectionRegistry : IDbConnectionRegistry
{
    private readonly WorkflowDataConnectionFactory factory;
    private readonly IConnectionStringProtector protector;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqliteDbConnectionRegistry"/> class~ 🔌.
    /// </summary>
    /// <param name="factory">Shared SQLite data-connection factory.</param>
    /// <param name="protector">Connection-string protector for at-rest encryption.</param>
    public SqliteDbConnectionRegistry(WorkflowDataConnectionFactory factory, IConnectionStringProtector protector)
    {
        this.factory = factory ?? throw new ArgumentNullException(nameof(factory));
        this.protector = protector ?? throw new ArgumentNullException(nameof(protector));
    }

    /// <inheritdoc/>
    public async Task<Option<DbConnectionDescriptor>> GetAsync(string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        await using var db = this.factory.Create();
        var rows = await RowsAsync(db, id, ct).ConfigureAwait(false);
        var entity = CaseTwins.Pick(rows, c => c.ConnectionId, id);

        return entity is null
            ? Option<DbConnectionDescriptor>.None
            : Option<DbConnectionDescriptor>.Some(this.ToDomain(entity));
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<DbConnectionDescriptor>> ListAsync(CancellationToken ct = default)
    {
        await using var db = this.factory.Create();
        var entities = await db.DbConnections.ToListAsync(token: ct).ConfigureAwait(false);
        return entities.Select(this.ToDomain).ToList();
    }

    /// <inheritdoc/>
    public async Task UpsertAsync(DbConnectionDescriptor descriptor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Id);

        // The transaction holds the write lock from the start, so two writes of one id don't both insert.
        var entity = this.ToEntity(descriptor);
        await using var db = await this.factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        var rows = await RowsAsync(db, descriptor.Id, ct).ConfigureAwait(false);
        var existing = CaseTwins.Pick(rows, c => c.ConnectionId, descriptor.Id);
        if (existing is not null)
        {
            await db.DbConnections
                .Where(c => c.ConnectionId == existing.ConnectionId && c.CaseTwin == existing.CaseTwin)
                .Set(c => c.ConnectionId, entity.ConnectionId) // the key too: its casing may have changed
                .Set(c => c.ProviderKey, entity.ProviderKey)
                .Set(c => c.ConnectionStringEncrypted, entity.ConnectionStringEncrypted)
                .Set(c => c.DisplayName, entity.DisplayName)
                .Set(c => c.Enabled, entity.Enabled)
                .UpdateAsync(token: ct)
                .ConfigureAwait(false);
        }
        else
        {
            // If there are twins, but none with this casing, it isn't clear which one to change. It becomes
            // one more: overwriting one would lose it, and an error would stop a server that has this id in
            // its configuration from starting.
            entity.CaseTwin = rows.Count == 0 ? 0 : rows.Max(c => c.CaseTwin) + 1;
            await db.InsertAsync(entity, token: ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        await using var db = await this.factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        var rows = await RowsAsync(db, id, ct).ConfigureAwait(false);
        var existing = CaseTwins.Pick(rows, c => c.ConnectionId, id);
        if (existing is null)
        {
            return false;
        }

        await db.DbConnections
            .Where(c => c.ConnectionId == id && c.CaseTwin == existing.CaseTwin)
            .DeleteAsync(token: ct)
            .ConfigureAwait(false);

        // If a twin is left, one has to have 0, or a new row could get the same id.
        if (existing.CaseTwin == 0 && rows.Count > 1)
        {
            var next = rows.Where(c => c.CaseTwin > 0).Min(c => c.CaseTwin);
            await db.DbConnections
                .Where(c => c.ConnectionId == id && c.CaseTwin == next)
                .Set(c => c.CaseTwin, 0)
                .UpdateAsync(token: ct)
                .ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    private static Task<List<DbConnectionEntity>> RowsAsync(WorkflowDataConnection db, string id, CancellationToken ct)
        => db.DbConnections.Where(c => c.ConnectionId == id).ToListAsync(token: ct);

    // ── Mapping helpers ────────────────────────────────────────────────────────────

    private DbConnectionEntity ToEntity(DbConnectionDescriptor descriptor) =>
        new()
        {
            ConnectionId = descriptor.Id,
            ProviderKey = descriptor.ProviderKey,
            ConnectionStringEncrypted = this.protector.Protect(descriptor.ConnectionString),
            DisplayName = descriptor.DisplayName,
            Enabled = descriptor.Enabled ? 1 : 0,
        };

    private DbConnectionDescriptor ToDomain(DbConnectionEntity entity) =>
        new(
            Id: entity.ConnectionId,
            ProviderKey: entity.ProviderKey,
            ConnectionString: this.protector.Unprotect(entity.ConnectionStringEncrypted),
            DisplayName: entity.DisplayName,
            Enabled: entity.Enabled != 0);
}

