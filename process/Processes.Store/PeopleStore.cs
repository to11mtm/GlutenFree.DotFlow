// <copyright file="PeopleStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Store;

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Data;
using Processes.Core;

/// <summary>A person with what is known about them.</summary>
/// <param name="Seat">Who, and the groups they are in.</param>
/// <param name="Name">Their name.</param>
/// <param name="Email">Their address.</param>
public sealed record KnownPerson(Seat Seat, string Name, string? Email);

/// <summary>Keeps the people of one tenant: names, addresses and groups, as the sign-in or an administrator said them last.</summary>
/// <param name="database">The database.</param>
/// <param name="tenant">Whose people.</param>
public sealed class PeopleStore(ProcessesDatabase database, string tenant)
{
    /// <summary>Keeps a person, or what changed about them.</summary>
    /// <param name="person">The person.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public Task SaveAsync(KnownPerson person, DateTimeOffset now, CancellationToken ct = default)
    {
        var (who, name, email, at) = (person.Seat.Person, person.Name, person.Email, now.ToUnixTimeMilliseconds());
        var groups = person.Seat.Groups.Distinct().Select(g => new PersonGroupRow { Tenant = tenant, Provider = who.Provider, Id = who.Id, GroupProvider = g.Provider, GroupId = g.Id }).ToList();
        return database.WriteAsync(
            async db =>
            {
                await db.Persons.InsertOrUpdateAsync(
                    () => new PersonRow { Tenant = tenant, Provider = who.Provider, Id = who.Id, Name = name, Email = email, ChangedAt = at },
                    p => new PersonRow { Name = name, Email = email, ChangedAt = at },
                    ct).ConfigureAwait(false);
                await db.PersonGroups.Where(g => g.Tenant == tenant && g.Provider == who.Provider && g.Id == who.Id).DeleteAsync(ct).ConfigureAwait(false);
                return groups.Count == 0 ? 0 : (await db.PersonGroups.BulkCopyAsync(new BulkCopyOptions { BulkCopyType = BulkCopyType.MultipleRows }, groups, ct).ConfigureAwait(false)).RowsCopied;
            },
            ct);
    }

    /// <summary>Erases a person's name, address and groups. What they decided stays, with their id.</summary>
    /// <param name="person">The person.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether there was one.</returns>
    public Task<bool> EraseAsync(PersonRef person, CancellationToken ct = default) => database.WriteAsync(
        async db =>
        {
            await db.PersonGroups.Where(g => g.Tenant == tenant && g.Provider == person.Provider && g.Id == person.Id).DeleteAsync(ct).ConfigureAwait(false);
            return await db.Persons.Where(p => p.Tenant == tenant && p.Provider == person.Provider && p.Id == person.Id).DeleteAsync(ct).ConfigureAwait(false) > 0;
        },
        ct);

    /// <summary>Finds the people of an audience: those named, and the members of its groups.</summary>
    /// <param name="who">The audience.</param>
    /// <param name="limit">The most people.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Those who are known, by id.</returns>
    public Task<List<KnownPerson>> OfAsync(Audience who, int limit, CancellationToken ct = default) => database.ReadAsync(async db =>
    {
        // As pairs in a table, not as conditions made in a loop: see TaskStore.CanDecide.
        var named = who.People.Distinct().Select(p => new Pair { Provider = p.Provider, Id = p.Id }).ToList();
        var groups = who.Groups.Distinct().Select(g => new Pair { Provider = g.Provider, Id = g.Id }).ToList();
        var persons = db.Persons.Where(p => p.Tenant == tenant);
        var found = new Dictionary<PersonRef, PersonRow>();
        if (named.Count > 0)
        {
            foreach (var row in await persons.Join(named.AsQueryable(db), p => new { p.Provider, p.Id }, n => new { n.Provider, n.Id }, (p, n) => p).Take(limit).ToListAsync(ct).ConfigureAwait(false))
            {
                found.TryAdd(new PersonRef(row.Provider, row.Id), row);
            }
        }

        if (groups.Count > 0)
        {
            var members = db.PersonGroups.Where(g => g.Tenant == tenant).Join(groups.AsQueryable(db), g => new { Provider = g.GroupProvider, Id = g.GroupId }, n => new { n.Provider, n.Id }, (g, n) => new { g.Provider, g.Id }).Distinct();
            foreach (var row in await persons.Join(members, p => new { p.Provider, p.Id }, m => new { m.Provider, m.Id }, (p, m) => p).OrderBy(p => p.Provider).ThenBy(p => p.Id).Take(limit).ToListAsync(ct).ConfigureAwait(false))
            {
                found.TryAdd(new PersonRef(row.Provider, row.Id), row);
            }
        }

        if (found.Count == 0)
        {
            return [];
        }

        var all = found.Keys.Select(p => new Pair { Provider = p.Provider, Id = p.Id }).ToList();
        var their = (await db.PersonGroups.Where(g => g.Tenant == tenant).Join(all.AsQueryable(db), g => new { g.Provider, g.Id }, n => new { n.Provider, n.Id }, (g, n) => g).ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(g => new PersonRef(g.Provider, g.Id), g => new GroupRef(g.GroupProvider, g.GroupId));
        return found.Take(limit).Select(f => new KnownPerson(new Seat(f.Key, [.. their[f.Key]]), f.Value.Name, f.Value.Email)).ToList();
    });

    /// <summary>Lists people by name.</summary>
    /// <param name="limit">The most.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The people, without their groups.</returns>
    public Task<List<KnownPerson>> ListAsync(int limit, CancellationToken ct = default) => database.ReadAsync(async db =>
        (await db.Persons.Where(p => p.Tenant == tenant).OrderBy(p => p.Name).ThenBy(p => p.Id).Take(limit).ToListAsync(ct).ConfigureAwait(false))
            .ConvertAll(p => new KnownPerson(new Seat(new PersonRef(p.Provider, p.Id), []), p.Name, p.Email)));
}

/// <summary>A provider and an id, to look for several at once.</summary>
internal sealed class Pair
{
    [LinqToDB.Mapping.Column(CanBeNull = false)]
    public string Provider { get; set; } = string.Empty;

    [LinqToDB.Mapping.Column(CanBeNull = false)]
    public string Id { get; set; } = string.Empty;
}
