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
/// <param name="SwitchedOff">Whether they left: they can't sign in, and nobody stands in for them.</param>
public sealed record KnownPerson(Seat Seat, string Name, string? Email, bool SwitchedOff = false);

/// <summary>That somebody is away, and who decides for them meanwhile.</summary>
/// <param name="Deputy">Who.</param>
/// <param name="From">From when.</param>
/// <param name="Until">Until when.</param>
public sealed record Absence(PersonRef Deputy, DateTimeOffset From, DateTimeOffset Until);

/// <summary>Something that was changed about a person.</summary>
/// <param name="At">When.</param>
/// <param name="By">By whom: a person, <c>sign-in</c> or <c>command line</c>.</param>
/// <param name="What">What.</param>
/// <param name="Person">About whom.</param>
/// <param name="Detail">More about it. Never names or addresses: those can be erased, and this can't.</param>
public sealed record PeopleLogLine(DateTimeOffset At, string By, string What, string Person, string Detail);

/// <summary>Keeps the people of one tenant: names, addresses and groups, as the sign-in or an administrator said them last.</summary>
/// <param name="database">The database.</param>
/// <param name="tenant">Whose people.</param>
public sealed class PeopleStore(ProcessesDatabase database, string tenant)
{
    /// <summary>Keeps a person, or what changed about them. Groups that a sign-in brought stay.</summary>
    /// <param name="person">The person, with the groups that an administrator gives them.</param>
    /// <param name="now">The time.</param>
    /// <param name="by">Who does it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>false</c> when this person was erased. Their id isn't used again: whoever got it would also get their history.</returns>
    public Task<bool> SaveAsync(KnownPerson person, DateTimeOffset now, string by = "command line", CancellationToken ct = default) => database.WriteAsync(
        async db =>
        {
            var who = person.Seat.Person;
            if (await this.Rows(db, who).AnyAsync(p => p.ErasedAt != null, ct).ConfigureAwait(false))
            {
                return db.GiveUp(false);
            }

            await this.NameAsync(db, who, person.Name, person.Email, now, ct).ConfigureAwait(false);
            if (await this.SetGroupsAsync(db, who, person.Seat.Groups, given: true, ct).ConfigureAwait(false) is { } change)
            {
                await LogAsync(db, tenant, now, by, "groups", who, change, ct).ConfigureAwait(false);
            }

            return true;
        },
        ct);

    /// <summary>Keeps what a sign-in said about somebody. Groups that an administrator gave stay.</summary>
    /// <param name="person">The person, with the groups of the sign-in.</param>
    /// <param name="knowsGroups">Whether the sign-in says anything about groups.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>false</c> when this person was switched off or erased.</returns>
    public Task<bool> SignedInAsync(KnownPerson person, bool knowsGroups, DateTimeOffset now, CancellationToken ct = default) => database.WriteAsync(
        async db =>
        {
            var who = person.Seat.Person;
            var known = await this.Rows(db, who).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (known is { SwitchedOffAt: not null } or { ErasedAt: not null })
            {
                return db.GiveUp(false);
            }

            await this.NameAsync(db, who, person.Name, person.Email ?? known?.Email, now, ct).ConfigureAwait(false);
            if (knowsGroups && await this.SetGroupsAsync(db, who, person.Seat.Groups, given: false, ct).ConfigureAwait(false) is { } change)
            {
                await LogAsync(db, tenant, now, "sign-in", "groups", who, change, ct).ConfigureAwait(false);
            }

            return true;
        },
        ct);

    /// <summary>Switches somebody off or on again. Off ends all their sessions at once.</summary>
    /// <param name="person">The person.</param>
    /// <param name="off">Off or on.</param>
    /// <param name="now">The time.</param>
    /// <param name="by">Who does it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether there is such a person.</returns>
    public Task<bool> SwitchAsync(PersonRef person, bool off, DateTimeOffset now, string by, CancellationToken ct = default) => database.WriteAsync(
        async db =>
        {
            long? at = off ? now.ToUnixTimeMilliseconds() : null;
            if (await this.Rows(db, person).Where(p => p.ErasedAt == null).Set(p => p.SwitchedOffAt, at).UpdateAsync(ct).ConfigureAwait(false) == 0)
            {
                return db.GiveUp(false);
            }

            await db.Sessions.Where(s => s.Tenant == tenant && s.Provider == person.Provider && s.Id == person.Id).DeleteAsync(ct).ConfigureAwait(false);
            await LogAsync(db, tenant, now, by, off ? "switched off" : "switched on", person, string.Empty, ct).ConfigureAwait(false);
            return true;
        },
        ct);

    /// <summary>Erases a person's name, address, groups and account. What they decided stays, with their id.</summary>
    /// <param name="person">The person.</param>
    /// <param name="now">The time.</param>
    /// <param name="by">Who does it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether there was one.</returns>
    public Task<bool> EraseAsync(PersonRef person, DateTimeOffset now, string by = "command line", CancellationToken ct = default) => database.WriteAsync(
        async db =>
        {
            long? at = now.ToUnixTimeMilliseconds();
            if (await this.Rows(db, person).Where(p => p.ErasedAt == null).Set(p => p.Name, string.Empty).Set(p => p.Email, (string?)null).Set(p => p.SwitchedOffAt, at).Set(p => p.ErasedAt, at).UpdateAsync(ct).ConfigureAwait(false) == 0)
            {
                return db.GiveUp(false);
            }

            await db.PersonGroups.Where(g => g.Tenant == tenant && g.Provider == person.Provider && g.Id == person.Id).DeleteAsync(ct).ConfigureAwait(false);
            await db.Sessions.Where(s => s.Tenant == tenant && s.Provider == person.Provider && s.Id == person.Id).DeleteAsync(ct).ConfigureAwait(false);
            await db.Absences.Where(a => a.Tenant == tenant && ((a.Provider == person.Provider && a.Id == person.Id) || (a.DeputyProvider == person.Provider && a.DeputyId == person.Id))).DeleteAsync(ct).ConfigureAwait(false);
            if (person.Provider == SignInStore.Local)
            {
                await db.Accounts.Where(a => a.Tenant == tenant && a.Id == person.Id).DeleteAsync(ct).ConfigureAwait(false);
                await db.Invitations.Where(i => i.Tenant == tenant && i.Id == person.Id).DeleteAsync(ct).ConfigureAwait(false);
            }

            await LogAsync(db, tenant, now, by, "erased", person, string.Empty, ct).ConfigureAwait(false);
            return true;
        },
        ct);

    /// <summary>Finds a person.</summary>
    /// <param name="person">Who.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The person, also when they are switched off; <c>null</c>: not known, or erased.</returns>
    public async Task<KnownPerson?> FindAsync(PersonRef person, CancellationToken ct = default) => (await this.OfAsync(Audience.Of(person), 1, true, ct).ConfigureAwait(false)).FirstOrDefault();

    /// <summary>Finds the people of an audience: those named, and the members of its groups.</summary>
    /// <param name="who">The audience.</param>
    /// <param name="limit">The most people.</param>
    /// <param name="alsoSwitchedOff">Whether to return those who left, too.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Those who are known, by id.</returns>
    public Task<List<KnownPerson>> OfAsync(Audience who, int limit, bool alsoSwitchedOff = false, CancellationToken ct = default) => database.ReadAsync(async db =>
    {
        // As pairs in a table, not as conditions made in a loop: see TaskStore.CanDecide.
        var named = who.People.Distinct().Select(p => new Pair { Provider = p.Provider, Id = p.Id }).ToList();
        var groups = who.Groups.Distinct().Select(g => new Pair { Provider = g.Provider, Id = g.Id }).ToList();
        var persons = db.Persons.Where(p => p.Tenant == tenant && p.ErasedAt == null && (alsoSwitchedOff || p.SwitchedOffAt == null));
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

        return await WithGroupsAsync(db, tenant, [.. found.Values.Take(limit)], ct).ConfigureAwait(false);
    });

    /// <summary>Lists the groups that an administrator gave to somebody.</summary>
    /// <param name="person">Who.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The groups.</returns>
    public Task<List<GroupRef>> GivenGroupsAsync(PersonRef person, CancellationToken ct = default) => database.ReadAsync(async db =>
        (await db.PersonGroups.Where(g => g.Tenant == tenant && g.Provider == person.Provider && g.Id == person.Id && g.Given).OrderBy(g => g.GroupId).ToListAsync(ct).ConfigureAwait(false)).ConvertAll(g => new GroupRef(g.GroupProvider, g.GroupId)));

    /// <summary>Finds those who stand in for some people now.</summary>
    /// <param name="absent">The people.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Each deputy, with the person they stand in for.</returns>
    public Task<List<(KnownPerson Deputy, PersonRef For)>> DeputiesAsync(IReadOnlyCollection<PersonRef> absent, DateTimeOffset now, CancellationToken ct = default) => database.ReadAsync(async db =>
    {
        if (absent.Count == 0)
        {
            return [];
        }

        var at = now.ToUnixTimeMilliseconds();
        var pairs = absent.Distinct().Select(p => new Pair { Provider = p.Provider, Id = p.Id }).ToList();
        var away = await db.Absences.Where(a => a.Tenant == tenant && a.FromAt <= at && a.UntilAt > at)
            .Join(pairs.AsQueryable(db), a => new { a.Provider, a.Id }, p => new { p.Provider, p.Id }, (a, p) => a)
            .Join(db.Persons.Where(p => p.Tenant == tenant && p.SwitchedOffAt == null), a => new { Provider = a.DeputyProvider, Id = a.DeputyId }, p => new { p.Provider, p.Id }, (a, p) => new { a.Provider, a.Id, Deputy = p })
            .ToListAsync(ct).ConfigureAwait(false);
        var deputies = (await WithGroupsAsync(db, tenant, [.. away.Select(a => a.Deputy).DistinctBy(d => (d.Provider, d.Id))], ct).ConfigureAwait(false)).ToDictionary(d => d.Seat.Person);
        return away.ConvertAll(a => (deputies[new PersonRef(a.Deputy.Provider, a.Deputy.Id)], new PersonRef(a.Provider, a.Id)));
    });

    /// <summary>Lists people by name.</summary>
    /// <param name="limit">The most.</param>
    /// <param name="search">A part of the name or the id.</param>
    /// <param name="alsoSwitchedOff">Whether to return those who left, too.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The people with their groups.</returns>
    public Task<List<KnownPerson>> ListAsync(int limit, string? search = null, bool alsoSwitchedOff = true, CancellationToken ct = default) => database.ReadAsync(async db =>
    {
        var people = db.Persons.Where(p => p.Tenant == tenant && p.ErasedAt == null && (alsoSwitchedOff || p.SwitchedOffAt == null));
        if (search is not null)
        {
            var part = search.ToLowerInvariant();
            people = people.Where(p => Sql.Lower(p.Name)!.Contains(part) || Sql.Lower(p.Id)!.Contains(part));
        }

        return await WithGroupsAsync(db, tenant, await people.OrderBy(p => p.Name).ThenBy(p => p.Id).Take(limit).ToListAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
    });

    /// <summary>Says when somebody is away, and who stands in.</summary>
    /// <param name="person">Who.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The absence, also one that is still to come or over; <c>null</c>: there is none.</returns>
    public Task<Absence?> AbsenceAsync(PersonRef person, CancellationToken ct = default) => database.ReadAsync(async db =>
        await db.Absences.FirstOrDefaultAsync(a => a.Tenant == tenant && a.Provider == person.Provider && a.Id == person.Id, ct).ConfigureAwait(false) is { } row
            ? new Absence(new PersonRef(row.DeputyProvider, row.DeputyId), TaskStore.Time(row.FromAt), TaskStore.Time(row.UntilAt))
            : null);

    /// <summary>Says that somebody is away, or isn't any more.</summary>
    /// <param name="person">Who.</param>
    /// <param name="absence">When, and who stands in; <c>null</c>: they are here.</param>
    /// <param name="now">The time.</param>
    /// <param name="by">Who says so.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public Task SetAbsenceAsync(PersonRef person, Absence? absence, DateTimeOffset now, string by, CancellationToken ct = default) => database.WriteAsync(
        async db =>
        {
            var gone = await db.Absences.Where(a => a.Tenant == tenant && a.Provider == person.Provider && a.Id == person.Id).DeleteAsync(ct).ConfigureAwait(false);
            if (absence is not null)
            {
                await db.InsertAsync(
                    new AbsenceRow { Tenant = tenant, Provider = person.Provider, Id = person.Id, DeputyProvider = absence.Deputy.Provider, DeputyId = absence.Deputy.Id, FromAt = absence.From.ToUnixTimeMilliseconds(), UntilAt = absence.Until.ToUnixTimeMilliseconds() },
                    token: ct).ConfigureAwait(false);
                await LogAsync(db, tenant, now, by, "away", person, $"{absence.Deputy.Provider}:{absence.Deputy.Id} stands in from {absence.From:yyyy-MM-dd HH:mm} to {absence.Until:yyyy-MM-dd HH:mm} UTC", ct).ConfigureAwait(false);
            }
            else if (gone > 0)
            {
                await LogAsync(db, tenant, now, by, "back", person, string.Empty, ct).ConfigureAwait(false);
            }

            return gone;
        },
        ct);

    /// <summary>Reads what was changed about people, the newest first.</summary>
    /// <param name="limit">The most lines.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The lines.</returns>
    public Task<List<PeopleLogLine>> LogAsync(int limit, CancellationToken ct = default) => database.ReadAsync(async db =>
        (await db.PeopleLog.Where(l => l.Tenant == tenant).OrderByDescending(l => l.Id).Take(limit).ToListAsync(ct).ConfigureAwait(false))
            .ConvertAll(l => new PeopleLogLine(TaskStore.Time(l.At), l.By, l.What, l.Person, l.Detail)));

    internal static Task<int> LogAsync(Db db, string tenant, DateTimeOffset now, string by, string what, PersonRef person, string detail, CancellationToken ct)
        => db.InsertAsync(new PeopleLogRow { Id = TaskStore.Text(Guid.CreateVersion7(now)), Tenant = tenant, At = now.ToUnixTimeMilliseconds(), By = by, What = what, Person = $"{person.Provider}:{person.Id}", Detail = detail }, token: ct);

    internal static async Task<List<KnownPerson>> WithGroupsAsync(Db db, string tenant, List<PersonRow> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var all = rows.ConvertAll(p => new Pair { Provider = p.Provider, Id = p.Id });
        var their = (await db.PersonGroups.Where(g => g.Tenant == tenant).Join(all.AsQueryable(db), g => new { g.Provider, g.Id }, n => new { n.Provider, n.Id }, (g, n) => g).ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(g => new PersonRef(g.Provider, g.Id), g => new GroupRef(g.GroupProvider, g.GroupId));
        return rows.ConvertAll(p => new PersonRef(p.Provider, p.Id) is var who ? new KnownPerson(new Seat(who, [.. their[who].Distinct()]), p.Name, p.Email, p.SwitchedOffAt is not null) : null!);
    }

    private IQueryable<PersonRow> Rows(Db db, PersonRef person) => db.Persons.Where(p => p.Tenant == tenant && p.Provider == person.Provider && p.Id == person.Id);

    private Task<int> NameAsync(Db db, PersonRef who, string name, string? email, DateTimeOffset now, CancellationToken ct)
    {
        var at = now.ToUnixTimeMilliseconds();
        return db.Persons.InsertOrUpdateAsync(
            () => new PersonRow { Tenant = tenant, Provider = who.Provider, Id = who.Id, Name = name, Email = email, ChangedAt = at },
            p => new PersonRow { Name = name, Email = email, ChangedAt = at },
            ct);
    }

    // What changed; null: nothing.
    private async Task<string?> SetGroupsAsync(Db db, PersonRef who, IReadOnlyCollection<GroupRef> groups, bool given, CancellationToken ct)
    {
        var rows = db.PersonGroups.Where(g => g.Tenant == tenant && g.Provider == who.Provider && g.Id == who.Id && g.Given == given);
        var before = (await rows.ToListAsync(ct).ConfigureAwait(false)).ConvertAll(g => new GroupRef(g.GroupProvider, g.GroupId));
        var (added, removed) = (groups.Except(before).ToList(), before.Except(groups).ToList());
        if (added.Count + removed.Count == 0)
        {
            return null;
        }

        await rows.DeleteAsync(ct).ConfigureAwait(false);
        var now = groups.Distinct().Select(g => new PersonGroupRow { Tenant = tenant, Provider = who.Provider, Id = who.Id, GroupProvider = g.Provider, GroupId = g.Id, Given = given }).ToList();
        if (now.Count > 0)
        {
            await db.PersonGroups.BulkCopyAsync(new BulkCopyOptions { BulkCopyType = BulkCopyType.MultipleRows }, now, ct).ConfigureAwait(false);
        }

        return string.Join(' ', added.Select(g => $"+{g.Provider}:{g.Id}").Concat(removed.Select(g => $"-{g.Provider}:{g.Id}")));
    }
}

/// <summary>A provider and an id, to look for several at once.</summary>
internal sealed class Pair
{
    [LinqToDB.Mapping.Column(CanBeNull = false)]
    public string Provider { get; set; } = string.Empty;

    [LinqToDB.Mapping.Column(CanBeNull = false)]
    public string Id { get; set; } = string.Empty;
}
