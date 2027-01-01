// <copyright file="SqlServerWaitTypeStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Repositories;

using System.Text.Json;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.DataProvider.SqlServer;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.SqlServer.Data;
using Workflow.Persistence.SqlServer.Data.Entities;

/// <summary>SQL Server <see cref="IWaitTypeStore"/>.</summary>
/// <remarks>
/// An answer locks the run and then its type. So whoever changes a type must not wait for a run or a wait, or the two block each other.
/// </remarks>
public sealed class SqlServerWaitTypeStore : IWaitTypeStore
{
    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="SqlServerWaitTypeStore"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    public SqlServerWaitTypeStore(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public async Task<WaitType?> GetAsync(string id, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        return await _factory.RunAsync<WaitType?>(
            async db =>
            {
                return await ReadAsync(db, id, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<WaitType>> ListAsync(CancellationToken ct = default)
    {
        return await _factory.RunAsync<IReadOnlyList<WaitType>>(
            async db =>
            {
                var types = await db.WaitTypes.OrderBy(t => t.Id).ToListAsync(token: ct).ConfigureAwait(false);
                var responders = (await db.WaitTypeResponders.ToListAsync(token: ct).ConfigureAwait(false)).ToLookup(r => r.WaitType, StringComparer.Ordinal);
                var ways = (await db.WaitTypeWays.ToListAsync(token: ct).ConfigureAwait(false)).ToLookup(w => w.WaitType, StringComparer.Ordinal);
                return types.Select(t => ToType(t, responders[t.Id], ways[t.Id])).ToList();
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> SaveAsync(WaitType type, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(type);
        KeyText.Require(type.Id, "wait type");
        foreach (var responder in type.Responders)
        {
            KeyText.Require(responder.Value, "responder");
        }

        return await _factory.RunAsync<bool>(
            async db =>
            {
                await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);

                // This locks the row, so an answer that is being checked against the type is stored first or sees the new rules.
                if (await ChangeAsync(db, type, ct).ConfigureAwait(false) == 0
                    && await AddAsync(db, type, ct).ConfigureAwait(false) == 0
                    && await ChangeAsync(db, type, ct).ConfigureAwait(false) == 0)
                {
                    return false;
                }

                await DeleteRulesAsync(db, type.Id, ct).ConfigureAwait(false);
                foreach (var responder in type.Responders.Distinct())
                {
                    await db.InsertAsync(new WaitTypeResponderEntity { WaitType = type.Id, Kind = responder.Kind, Value = responder.Value }, token: ct).ConfigureAwait(false);
                }

                foreach (var way in type.Ways.Distinct(StringComparer.Ordinal))
                {
                    await db.InsertAsync(new WaitTypeWayEntity { WaitType = type.Id, Way = way }, token: ct).ConfigureAwait(false);
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
                return true;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteAsync(string id, bool fromSettings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (!KeyText.IsPossible(id))
        {
            return false;
        }

        var settings = fromSettings;
        return await _factory.RunAsync<bool>(
            async db =>
            {
                await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
                if (await db.WaitTypes.Where(t => t.Id == id && t.FromSettings == settings).DeleteAsync(token: ct).ConfigureAwait(false) == 0)
                {
                    return false;
                }

                await DeleteRulesAsync(db, id, ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return true;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, int>> CountWaitsAsync(CancellationToken ct = default)
    {
        return await _factory.RunAsync<IReadOnlyDictionary<string, int>>(
            async db =>
            {
                var counts = await db.RunWaits
                    .Where(w => w.WaitType != null && w.AnsweredAt == null && w.TimedOutAt == null)
                    .GroupBy(w => w.WaitType!)
                    .Select(g => new { Type = g.Key, Count = g.Count() })
                    .ToListAsync(token: ct)
                    .ConfigureAwait(false);
                return counts.ToDictionary(c => c.Type, c => c.Count, StringComparer.Ordinal);
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>Reads a type. In a transaction, it can't change before the end of that.</summary>
    /// <param name="db">The connection.</param>
    /// <param name="id">The type's name.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The type; <c>null</c> when there is none.</returns>
    internal static async Task<WaitType?> ReadAsync(WorkflowDataConnection db, string id, CancellationToken ct)
    {
        if (!KeyText.IsPossible(id))
        {
            return null;
        }

        if (await db.WaitTypes.AsSqlServer().WithHoldLock().Where(t => t.Id == id).FirstOrDefaultAsync(token: ct).ConfigureAwait(false) is not { } type)
        {
            return null;
        }

        return ToType(
            type,
            await db.WaitTypeResponders.Where(r => r.WaitType == id).ToListAsync(token: ct).ConfigureAwait(false),
            await db.WaitTypeWays.Where(w => w.WaitType == id).ToListAsync(token: ct).ConfigureAwait(false));
    }

    private static WaitType ToType(WaitTypeEntity t, IEnumerable<WaitTypeResponderEntity> responders, IEnumerable<WaitTypeWayEntity> ways) => new(
        t.Id,
        t.DisplayName,
        responders.Select(r => new WaitResponder(r.Kind, r.Value)).OrderBy(r => r.Kind, StringComparer.Ordinal).ThenBy(r => r.Value, StringComparer.Ordinal).ToList(),
        ways.Select(w => w.Way).Order(StringComparer.Ordinal).ToList(),
        t.FromSettings)
    {
        Replaces = t.Replaces,
        Answers = t.Answers is null ? Array.Empty<AnswerRule>() : JsonSerializer.Deserialize<AnswerRule[]>(t.Answers)!,
    };

    // 0: there is none, or the settings have it and this one isn't from there.
    private static Task<int> ChangeAsync(WorkflowDataConnection db, WaitType type, CancellationToken ct)
    {
        var fromSettings = type.FromSettings;
        var replaces = type.Replaces;
        var answers = type.Answers.Count == 0 ? null : JsonSerializer.Serialize(type.Answers);
        return db.WaitTypes
            .Where(t => t.Id == type.Id && (!t.FromSettings || fromSettings))
            .Set(t => t.DisplayName, type.DisplayName)
            .Set(t => t.FromSettings, fromSettings)
            .Set(t => t.Replaces, replaces)
            .Set(t => t.Answers, answers)
            .UpdateAsync(token: ct);
    }

    private static Task<int> AddAsync(WorkflowDataConnection db, WaitType type, CancellationToken ct)
    {
        var answers = type.Answers.Count == 0 ? null : JsonSerializer.Serialize(type.Answers);
        return db.WaitTypes
            .Merge(MergeHint.OneAtATime)
            .Using(db.SelectQuery(() => new WaitTypeEntity { Id = type.Id, DisplayName = type.DisplayName, FromSettings = type.FromSettings, Replaces = type.Replaces, Answers = answers }))
            .OnTargetKey()
            .InsertWhenNotMatched()
            .MergeAsync(ct);
    }

    private static async Task DeleteRulesAsync(WorkflowDataConnection db, string id, CancellationToken ct)
    {
        await db.WaitTypeResponders.Where(r => r.WaitType == id).DeleteAsync(token: ct).ConfigureAwait(false);
        await db.WaitTypeWays.Where(w => w.WaitType == id).DeleteAsync(token: ct).ConfigureAwait(false);
    }
}
