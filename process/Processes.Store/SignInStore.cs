// <copyright file="SignInStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Store;

using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Async;
using Processes.Core;

/// <summary>Somebody who is signed in.</summary>
/// <param name="Tenant">Where.</param>
/// <param name="Person">Who, as they are known now.</param>
/// <param name="StandsInFor">Those who are away and named this person.</param>
/// <param name="Way">How they signed in.</param>
/// <param name="Verified">Whether that proved who they are.</param>
public sealed record SignedIn(string Tenant, KnownPerson Person, IReadOnlyList<Seat> StandsInFor, string Way, bool Verified);

/// <summary>An invitation to choose a password.</summary>
/// <param name="Tenant">Where.</param>
/// <param name="Id">For which account; <c>null</c>: for the first administrator, who chooses the name too.</param>
public sealed record Invitation(string Tenant, string? Id);

/// <summary>Keeps who is signed in, and the accounts for those without another way to sign in.</summary>
/// <param name="database">The database.</param>
/// <remarks>Sessions and invitations are kept as hashes. Whoever reads the database can't sign in with them.</remarks>
public sealed class SignInStore(ProcessesDatabase database)
{
    /// <summary>Gets the database, for the other things that are kept there.</summary>
    public ProcessesDatabase Database => database;

    /// <summary>The provider of the people who have an account here.</summary>
    public const string Local = "local";

    /// <summary>How often a password can be wrong before the account has a pause.</summary>
    public const int FreeTries = 5;

    /// <summary>Starts a session.</summary>
    /// <param name="tenant">Where.</param>
    /// <param name="person">Who.</param>
    /// <param name="way">How they signed in.</param>
    /// <param name="verified">Whether that proved who they are.</param>
    /// <param name="now">The time.</param>
    /// <param name="length">How long it lasts.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The secret of the session; <c>null</c>: this person isn't known or was switched off.</returns>
    public Task<string?> StartAsync(string tenant, PersonRef person, string way, bool verified, DateTimeOffset now, TimeSpan length, CancellationToken ct = default)
    {
        var (secret, at) = (Secret(), now.ToUnixTimeMilliseconds());
        return database.WriteAsync(
            async db =>
            {
                // Locks the person, so that switching them off at the same moment doesn't miss this session.
                if (await db.Persons.Where(p => p.Tenant == tenant && p.Provider == person.Provider && p.Id == person.Id && p.SwitchedOffAt == null).Set(p => p.ChangedAt, p => p.ChangedAt).UpdateAsync(ct).ConfigureAwait(false) == 0)
                {
                    return db.GiveUp((string?)null);
                }

                await db.Sessions.Where(s => s.EndsAt <= at).DeleteAsync(ct).ConfigureAwait(false);
                await db.InsertAsync(
                    new SessionRow { Hash = Hash(secret), Tenant = tenant, Provider = person.Provider, Id = person.Id, Way = way, Verified = verified, CreatedAt = at, EndsAt = (now + length).ToUnixTimeMilliseconds() },
                    token: ct).ConfigureAwait(false);
                return secret;
            },
            ct);
    }

    /// <summary>Finds who a session belongs to, with their groups as they are now.</summary>
    /// <param name="secret">The secret of the session.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Who; <c>null</c>: it is over.</returns>
    public Task<SignedIn?> FindAsync(string secret, DateTimeOffset now, CancellationToken ct = default)
    {
        var (hash, at) = (Hash(secret), now.ToUnixTimeMilliseconds());
        return database.ReadAsync(async db =>
        {
            var found = await db.Sessions.Where(s => s.Hash == hash && s.EndsAt > at)
                .Join(db.Persons.Where(p => p.SwitchedOffAt == null), s => new { s.Tenant, s.Provider, s.Id }, p => new { p.Tenant, p.Provider, p.Id }, (s, p) => new { s.Way, s.Verified, Person = p })
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (found is null)
            {
                return null;
            }

            var (tenant, me) = (found.Person.Tenant, found.Person);
            var away = await db.Absences.Where(a => a.Tenant == tenant && a.DeputyProvider == me.Provider && a.DeputyId == me.Id && a.FromAt <= at && a.UntilAt > at)
                .Join(db.Persons.Where(p => p.SwitchedOffAt == null), a => new { a.Tenant, a.Provider, a.Id }, p => new { p.Tenant, p.Provider, p.Id }, (a, p) => p)
                .ToListAsync(ct).ConfigureAwait(false);
            var known = await PeopleStore.WithGroupsAsync(db, tenant, [me, .. away], ct).ConfigureAwait(false);
            return new SignedIn(tenant, known[0], [.. known.Skip(1).Select(k => k.Seat)], found.Way, found.Verified);
        });
    }

    /// <summary>Ends a session.</summary>
    /// <param name="secret">Its secret.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public Task EndAsync(string secret, CancellationToken ct = default)
    {
        var hash = Hash(secret);
        return database.WriteAsync(db => db.Sessions.Where(s => s.Hash == hash).DeleteAsync(ct), ct);
    }

    /// <summary>Ends the sessions of a person.</summary>
    /// <param name="tenant">Where.</param>
    /// <param name="person">Who.</param>
    /// <param name="except">The secret of the one that stays.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many.</returns>
    public Task<int> EndAllAsync(string tenant, PersonRef person, string? except = null, CancellationToken ct = default)
    {
        var stays = except is null ? string.Empty : Hash(except);
        return database.WriteAsync(db => db.Sessions.Where(s => s.Tenant == tenant && s.Provider == person.Provider && s.Id == person.Id && s.Hash != stays).DeleteAsync(ct), ct);
    }

    /// <summary>Lets somebody choose a password. An older invitation stops working.</summary>
    /// <param name="tenant">Where.</param>
    /// <param name="id">For which account; <c>null</c>: for the first administrator.</param>
    /// <param name="now">The time.</param>
    /// <param name="length">How long it is good for.</param>
    /// <param name="by">Who invites.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The secret of the invitation. It isn't kept.</returns>
    public async Task<string> InviteAsync(string tenant, string? id, DateTimeOffset now, TimeSpan length, string by, CancellationToken ct = default)
    {
        var secret = Secret();
        await database.WriteAsync(
            async db =>
            {
                await db.Invitations.Where(i => i.Tenant == tenant && (id == null ? i.Id == null : i.Id == id)).DeleteAsync(ct).ConfigureAwait(false);
                await db.InsertAsync(new InvitationRow { Hash = Hash(secret), Tenant = tenant, Id = id, EndsAt = (now + length).ToUnixTimeMilliseconds() }, token: ct).ConfigureAwait(false);
                return id is null ? 0 : await PeopleStore.LogAsync(db, tenant, now, by, "invited", new PersonRef(Local, id), string.Empty, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
        return secret;
    }

    /// <summary>Finds an invitation.</summary>
    /// <param name="secret">Its secret.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The invitation; <c>null</c>: it was used, or is over.</returns>
    public Task<Invitation?> InvitationAsync(string secret, DateTimeOffset now, CancellationToken ct = default)
    {
        var (hash, at) = (Hash(secret), now.ToUnixTimeMilliseconds());
        return database.ReadAsync(async db => await db.Invitations.FirstOrDefaultAsync(i => i.Hash == hash && i.EndsAt > at, ct).ConfigureAwait(false) is { } row ? new Invitation(row.Tenant, row.Id) : null);
    }

    /// <summary>Uses an invitation, once. All sessions of the account end.</summary>
    /// <param name="secret">Its secret.</param>
    /// <param name="first">The first administrator, for an invitation without an account.</param>
    /// <param name="password">The password's hash.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whose account it is; <c>null</c>: it was used, or is over, or the name is taken.</returns>
    public Task<PersonRef?> AcceptAsync(string secret, KnownPerson? first, string password, DateTimeOffset now, CancellationToken ct = default)
    {
        var (hash, at) = (Hash(secret), now.ToUnixTimeMilliseconds());
        return database.WriteAsync(
            async db =>
            {
                var row = await db.Invitations.FirstOrDefaultAsync(i => i.Hash == hash && i.EndsAt > at, ct).ConfigureAwait(false);

                // Whoever deletes it has it: of two at the same time, the second finds nothing to delete.
                if (row is null || (row.Id is null && first is null) || await db.Invitations.Where(i => i.Hash == hash).DeleteAsync(ct).ConfigureAwait(false) == 0)
                {
                    return db.GiveUp((PersonRef?)null);
                }

                var person = row.Id is null ? first!.Seat.Person : new PersonRef(Local, row.Id);
                if (row.Id is null)
                {
                    if (await db.Persons.InsertOrUpdateAsync(() => new PersonRow { Tenant = row.Tenant, Provider = Local, Id = person.Id, Name = first!.Name, Email = first.Email, ChangedAt = at }, null, ct).ConfigureAwait(false) == 0)
                    {
                        return db.GiveUp((PersonRef?)null);
                    }

                    foreach (var group in first!.Seat.Groups)
                    {
                        await db.InsertAsync(new PersonGroupRow { Tenant = row.Tenant, Provider = Local, Id = person.Id, GroupProvider = group.Provider, GroupId = group.Id, Given = true }, token: ct).ConfigureAwait(false);
                    }
                }
                else if (!await db.Persons.AnyAsync(p => p.Tenant == row.Tenant && p.Provider == Local && p.Id == row.Id && p.SwitchedOffAt == null, ct).ConfigureAwait(false))
                {
                    return db.GiveUp((PersonRef?)null);
                }

                await db.Accounts.InsertOrUpdateAsync(
                    () => new AccountRow { Tenant = row.Tenant, Id = person.Id, Password = password, Failed = 0, LockedUntil = null, ChangedAt = at },
                    a => new AccountRow { Password = password, Failed = 0, LockedUntil = null, ChangedAt = at },
                    ct).ConfigureAwait(false);
                await db.Sessions.Where(s => s.Tenant == row.Tenant && s.Provider == Local && s.Id == person.Id).DeleteAsync(ct).ConfigureAwait(false);
                await PeopleStore.LogAsync(db, row.Tenant, now, $"{Local}:{person.Id}", row.Id is null ? "first administrator" : "password chosen", person, string.Empty, ct).ConfigureAwait(false);
                return person;
            },
            ct);
    }

    /// <summary>Begins to check a password. The try counts as wrong until <see cref="PasswordWasRightAsync"/>, so many at once are no way around the limit.</summary>
    /// <param name="tenant">Where.</param>
    /// <param name="id">Whose.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The password's hash; <c>null</c>: there is no such account, or it has a pause.</returns>
    public Task<string?> BeginTryAsync(string tenant, string id, DateTimeOffset now, CancellationToken ct = default)
    {
        var at = now.ToUnixTimeMilliseconds();
        return database.WriteAsync(
            async db =>
            {
                // The update locks the account and counts; what it read is what nobody else read.
                if (await db.Accounts.Where(a => a.Tenant == tenant && a.Id == id && (a.LockedUntil == null || a.LockedUntil <= at)).Set(a => a.Failed, a => a.Failed + 1).UpdateAsync(ct).ConfigureAwait(false) == 0)
                {
                    return db.GiveUp((string?)null);
                }

                var account = await db.Accounts.FirstAsync(a => a.Tenant == tenant && a.Id == id, ct).ConfigureAwait(false);
                if (account.Failed >= FreeTries)
                {
                    // 30 seconds, then twice as long each time, up to 15 minutes. Never for good: otherwise anybody could lock anybody out.
                    long? until = (now + TimeSpan.FromSeconds(Math.Min(900, 30 * Math.Pow(2, Math.Min(account.Failed - FreeTries, 10))))).ToUnixTimeMilliseconds();
                    await db.Accounts.Where(a => a.Tenant == tenant && a.Id == id).Set(a => a.LockedUntil, until).UpdateAsync(ct).ConfigureAwait(false);
                }

                return account.Password;
            },
            ct);
    }

    /// <summary>Says that the password was right.</summary>
    /// <param name="tenant">Where.</param>
    /// <param name="id">Whose.</param>
    /// <param name="was">The hash that was checked. If it isn't the current one any more, nothing happens.</param>
    /// <param name="better">A stronger hash of the same or a new password, to keep instead.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether it still was the current one.</returns>
    public Task<bool> PasswordWasRightAsync(string tenant, string id, string was, string? better = null, CancellationToken ct = default)
    {
        var keep = better ?? was;
        return database.WriteAsync(
            async db => await db.Accounts.Where(a => a.Tenant == tenant && a.Id == id && a.Password == was).Set(a => a.Failed, 0).Set(a => a.LockedUntil, (long?)null).Set(a => a.Password, keep).UpdateAsync(ct).ConfigureAwait(false) == 1,
            ct);
    }

    /// <summary>Says whether anybody has an account.</summary>
    /// <param name="tenant">Where.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether there is one.</returns>
    public Task<bool> HasAccountsAsync(string tenant, CancellationToken ct = default) => database.ReadAsync(db => db.Accounts.AnyAsync(a => a.Tenant == tenant, ct));

    // 32 random bytes: nobody can guess one from its hash, so a slow hash would only slow down each request.
    private static string Secret() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Hash(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
}
