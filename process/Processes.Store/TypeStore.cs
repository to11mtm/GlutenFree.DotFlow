// <copyright file="TypeStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Store;

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Async;

/// <summary>A version of a task type, as it is kept.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Version">The version, from 1.</param>
/// <param name="Definition">The definition, as it was written.</param>
/// <param name="Page">The template of its page.</param>
/// <param name="Parts">The shared parts, as JSON.</param>
/// <param name="PublishedAt">When.</param>
/// <param name="PublishedBy">By whom.</param>
public sealed record StoredType(string Name, int Version, string Definition, string Page, string Parts, DateTimeOffset PublishedAt, string PublishedBy);

/// <summary>A type in a list.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Version">The current version.</param>
/// <param name="PublishedAt">Since when.</param>
/// <param name="PublishedBy">By whom.</param>
public sealed record TypeLine(string Name, int Version, DateTimeOffset PublishedAt, string PublishedBy);

/// <summary>Keeps the task types of one tenant. A published version never changes.</summary>
/// <param name="database">The database.</param>
/// <param name="tenant">Whose types.</param>
public sealed class TypeStore(ProcessesDatabase database, string tenant)
{
    /// <summary>Publishes a type. The same content again is the same version.</summary>
    /// <param name="name">Its name.</param>
    /// <param name="definition">The definition.</param>
    /// <param name="page">The template of its page.</param>
    /// <param name="parts">The shared parts, as JSON.</param>
    /// <param name="fingerprint">The same for the same content.</param>
    /// <param name="by">Who publishes it.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The version, and whether it is new.</returns>
    public async Task<(int Version, bool IsNew)> PublishAsync(string name, string definition, string page, string parts, string fingerprint, string by, DateTimeOffset now, CancellationToken ct = default)
    {
        while (true)
        {
            var result = await database.WriteAsync<(int Version, bool IsNew)?>(
                async db =>
                {
                    var last = await db.Types.Where(t => t.Tenant == tenant && t.Name == name).OrderByDescending(t => t.Version).Select(t => new { t.Version, t.Fingerprint }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
                    if (last?.Fingerprint == fingerprint)
                    {
                        return (last.Version, false);
                    }

                    var (version, at) = ((last?.Version ?? 0) + 1, now.ToUnixTimeMilliseconds());
                    var added = await db.Types.InsertOrUpdateAsync(
                        () => new TypeRow { Tenant = tenant, Name = name, Version = version, Definition = definition, Page = page, Parts = parts, Fingerprint = fingerprint, PublishedAt = at, PublishedBy = by },
                        null,
                        ct).ConfigureAwait(false);
                    return added == 1 ? (version, true) : null;
                },
                ct).ConfigureAwait(false);
            if (result is { } done)
            {
                return done;
            }

            // Another server published this version at the same moment. Look again: perhaps it was the same content.
        }
    }

    /// <summary>Says which version is current.</summary>
    /// <param name="name">The type.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The version; <c>null</c>: there is no such type.</returns>
    public Task<int?> CurrentAsync(string name, CancellationToken ct = default)
        => database.ReadAsync(db => db.Types.Where(t => t.Tenant == tenant && t.Name == name).MaxAsync(t => (int?)t.Version, ct));

    /// <summary>Reads a version.</summary>
    /// <param name="name">The type.</param>
    /// <param name="version">The version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The type; <c>null</c>: there is none.</returns>
    public Task<StoredType?> ReadAsync(string name, int version, CancellationToken ct = default) => database.ReadAsync(async db =>
        await db.Types.FirstOrDefaultAsync(t => t.Tenant == tenant && t.Name == name && t.Version == version, ct).ConfigureAwait(false) is { } t
            ? new StoredType(t.Name, t.Version, t.Definition, t.Page, t.Parts, TaskStore.Time(t.PublishedAt), t.PublishedBy)
            : null);

    /// <summary>Lists the types with their current version.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The types by name.</returns>
    public Task<List<TypeLine>> ListAsync(CancellationToken ct = default) => database.ReadAsync(async db =>
        (await db.Types.Where(t => t.Tenant == tenant)
            .Join(db.Types.Where(t => t.Tenant == tenant).GroupBy(t => t.Name).Select(g => new { Name = g.Key, Version = g.Max(t => t.Version) }), t => new { t.Name, t.Version }, m => new { m.Name, m.Version }, (t, m) => t)
            .OrderBy(t => t.Name).Select(t => new { t.Name, t.Version, t.PublishedAt, t.PublishedBy }).ToListAsync(ct).ConfigureAwait(false))
            .ConvertAll(t => new TypeLine(t.Name, t.Version, TaskStore.Time(t.PublishedAt), t.PublishedBy)));
}
