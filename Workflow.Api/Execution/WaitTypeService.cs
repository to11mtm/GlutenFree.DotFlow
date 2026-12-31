// <copyright file="WaitTypeService.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Execution;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Workflow.Modules.Abstractions;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>What became of a change to a type.</summary>
public enum WaitTypeChange
{
    /// <summary>It counts from now on.</summary>
    Done,

    /// <summary>The server's settings have the type, so it can only be changed there.</summary>
    Locked,

    /// <summary>Open waits use the type, and the caller hasn't confirmed that they are affected.</summary>
    NeedsConfirmation,

    /// <summary>There is no such type.</summary>
    NotFound,
}

/// <summary>
/// The types of waits: the ones of the server's settings, which are written to the database when the server starts, and the ones an
/// administrator saves. Every change is written to the audit log first, so that none is made without a trace.
/// </summary>
public sealed class WaitTypeService : IWaitTypes
{
    // In the audit log, for changes that the server makes when its settings have changed.
    private const string Settings = "server settings";

    private readonly IWaitTypeStore store;
    private readonly IAuditLog? audit;
    private readonly WaitTypeOptions options;
    private readonly ILogger<WaitTypeService> logger;

    /// <summary>Initializes a new instance of the <see cref="WaitTypeService"/> class.</summary>
    /// <param name="store">The types.</param>
    /// <param name="audit">The audit log, if there is one.</param>
    /// <param name="options">The types in the server's settings.</param>
    /// <param name="logger">The logger.</param>
    public WaitTypeService(IWaitTypeStore store, IAuditLog? audit, WaitTypeOptions options, ILogger<WaitTypeService> logger)
    {
        this.store = store;
        this.audit = audit;
        this.options = options;
        this.logger = logger;
    }

    /// <summary>Lists the types, with the number of open waits of each.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The types.</returns>
    public async Task<IReadOnlyList<(WaitType Type, int OpenWaits)>> ListAsync(CancellationToken ct = default)
    {
        var types = await this.store.ListAsync(ct).ConfigureAwait(false);
        var counts = await this.store.CountWaitsAsync(ct).ConfigureAwait(false);
        return types.Select(t => (t, counts.GetValueOrDefault(t.Id))).ToList();
    }

    /// <summary>Adds or changes a type.</summary>
    /// <param name="type">The type.</param>
    /// <param name="change">Who does it.</param>
    /// <param name="confirmed">Whether the caller knows that open waits are affected.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What became of it, and how many open waits it affects.</returns>
    public async Task<(WaitTypeChange Change, int OpenWaits)> SaveAsync(WaitType type, ChangeContext change, bool confirmed, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(type);
        var before = await this.store.GetAsync(type.Id, ct).ConfigureAwait(false);
        if (before is { FromSettings: true } && !type.FromSettings)
        {
            return (WaitTypeChange.Locked, 0);
        }

        var affected = before is not null && before.HasSameRulesAs(type) ? 0 : await this.CountAsync(type.Id, ct).ConfigureAwait(false);
        if (affected > 0 && !confirmed)
        {
            return (WaitTypeChange.NeedsConfirmation, affected);
        }

        await this.RecordAsync(AuditActions.WaitTypeSave, type.Id, before, type, change, ct).ConfigureAwait(false);
        return (await this.store.SaveAsync(type, ct).ConfigureAwait(false) ? WaitTypeChange.Done : WaitTypeChange.Locked, affected);
    }

    /// <summary>Deletes a type. Nobody can answer its open waits then.</summary>
    /// <param name="id">Its name.</param>
    /// <param name="change">Who does it.</param>
    /// <param name="confirmed">Whether the caller knows that open waits are affected.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What became of it, and how many open waits it affects.</returns>
    public async Task<(WaitTypeChange Change, int OpenWaits)> DeleteAsync(string id, ChangeContext change, bool confirmed, CancellationToken ct = default)
    {
        var before = await this.store.GetAsync(id, ct).ConfigureAwait(false);
        if (before is null)
        {
            return (WaitTypeChange.NotFound, 0);
        }

        if (before.FromSettings)
        {
            return (WaitTypeChange.Locked, 0);
        }

        var affected = await this.CountAsync(id, ct).ConfigureAwait(false);
        if (affected > 0 && !confirmed)
        {
            return (WaitTypeChange.NeedsConfirmation, affected);
        }

        await this.RecordAsync(AuditActions.WaitTypeDelete, id, before, null, change, ct).ConfigureAwait(false);
        return (await this.store.DeleteAsync(id, fromSettings: false, ct).ConfigureAwait(false) ? WaitTypeChange.Done : WaitTypeChange.NotFound, affected);
    }

    /// <summary>
    /// Writes the types of the settings to the database, and deletes those that were there and no longer are. For the start of the server.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that ends when the database has them.</returns>
    public async Task ApplySettingsAsync(CancellationToken ct = default)
    {
        var stored = (await this.store.ListAsync(ct).ConfigureAwait(false)).ToDictionary(t => t.Id, StringComparer.Ordinal);
        var change = new ChangeContext(Settings, ActorVerified: true);
        foreach (var (id, rules) in this.options.Types)
        {
            var type = (rules ?? new WaitTypeRules()).ToType(id, fromSettings: true);
            var before = stored.GetValueOrDefault(id);
            if (before is { FromSettings: true } && before.HasSameRulesAs(type) && before.DisplayName == type.DisplayName)
            {
                continue;
            }

            var (_, affected) = await this.SaveAsync(type, change, confirmed: true, ct).ConfigureAwait(false);
            this.logger.LogInformation("The wait type {WaitType} is now as in the server's settings. Open waits with other rules than before: {Affected}", id, affected);
        }

        foreach (var gone in stored.Values.Where(t => t.FromSettings && !this.options.Types.ContainsKey(t.Id)))
        {
            var affected = await this.CountAsync(gone.Id, ct).ConfigureAwait(false);
            await this.RecordAsync(AuditActions.WaitTypeDelete, gone.Id, gone, null, change, ct).ConfigureAwait(false);
            await this.store.DeleteAsync(gone.Id, fromSettings: true, ct).ConfigureAwait(false);
            this.logger.Log(
                affected > 0 ? LogLevel.Warning : LogLevel.Information,
                "The wait type {WaitType} is no longer in the server's settings and was deleted. Open waits that nobody can answer now: {Affected}",
                gone.Id,
                affected);
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, bool>> FindAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default)
        => (await this.store.ListAsync(cancellationToken).ConfigureAwait(false))
            .Where(t => ids.Contains(t.Id))
            .ToDictionary(t => t.Id, t => t.Ways.Contains(WaitWays.Address), StringComparer.Ordinal);

    // The log knows its targets by a Guid, and a type has a name. The same name is always the same target.
    private static Guid TargetId(string id) => new(SHA256.HashData(Encoding.UTF8.GetBytes("wait-type:" + id)).AsSpan(0, 16));

    private static string Describe(WaitType type)
    {
        var who = type.Responders.Count == 0 ? "nobody named" : string.Join(", ", type.Responders.Select(r => $"{r.Kind} {r.Value}"));
        return $"{who}; ways: {string.Join(", ", type.Ways)}{(type.Replaces ? "; newer approvals replace older ones" : string.Empty)}{(type.FromSettings ? "; from the settings" : string.Empty)}";
    }

    private async Task<int> CountAsync(string id, CancellationToken ct)
        => (await this.store.CountWaitsAsync(ct).ConfigureAwait(false)).GetValueOrDefault(id);

    private async Task RecordAsync(string action, string id, WaitType? before, WaitType? after, ChangeContext change, CancellationToken ct)
    {
        if (this.audit is null)
        {
            this.logger.LogWarning("The change to the wait type {WaitType} is not in an audit log, because the store of workflows keeps none", id);
            return;
        }

        var details = new Dictionary<string, string> { ["waitType"] = id };
        if (before is not null)
        {
            details["before"] = Describe(before);
        }

        if (after is not null)
        {
            details["after"] = Describe(after);
        }

        await this.audit.RecordAsync(new AuditEntry(change, action, AuditTargets.WaitType, TargetId(id), Details: details), ct).ConfigureAwait(false);
    }
}
