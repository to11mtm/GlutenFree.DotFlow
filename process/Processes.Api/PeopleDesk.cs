// <copyright file="PeopleDesk.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api;

using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Processes.Api.SignIn;
using Processes.Core;
using Processes.Store;
using Processes.Types;

/// <summary>Why something wasn't done.</summary>
/// <param name="Status">The status of the answer.</param>
/// <param name="Code">Why, for programs.</param>
/// <param name="Text">Why, for people.</param>
internal sealed record Refused(int Status, string Code, string Text)
{
    public static Refused Nobody { get; } = new(404, "notFound", "There is nobody with this id.");

    public static Refused Yourself { get; } = new(409, "yourself", "You can't do this to yourself. Ask another administrator.");

    public static Refused Invalid(string text) => new(422, "invalid", text);
}

/// <summary>What is done about people. The API and the pages both go through here.</summary>
internal sealed class PeopleDesk(SignInStore signInStore, SignInSettings signIn, TypeCatalog catalog, ProcessesDatabase database, TimeProvider time, ILogger<PeopleDesk> logger)
{
    private static readonly TimeSpan InvitationLength = TimeSpan.FromDays(3);

    public PeopleStore Store(ClaimsPrincipal user) => new(database, user.FindFirstValue(Access.TenantClaim)!);

    /// <summary>Says that somebody is away.</summary>
    /// <param name="user">Who says so.</param>
    /// <param name="person">Who is away.</param>
    /// <param name="deputy">Who stands in.</param>
    /// <param name="from">From when.</param>
    /// <param name="until">Until when.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Why not; <c>null</c>: it is done.</returns>
    public async Task<Refused?> AwayAsync(ClaimsPrincipal user, PersonRef person, string deputy, DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        var (store, now) = (this.Store(user), time.GetUtcNow());
        if (until <= from || until <= now || until - from > TimeSpan.FromDays(366))
        {
            return Refused.Invalid("until has to be later than from and than now, and at most a year later.");
        }

        if (!Names.TryPerson(deputy, out var who) || who == person || await store.FindAsync(who, ct) is not { SwitchedOff: false })
        {
            return Refused.Invalid("deputy has to be somebody else who is known here.");
        }

        if (await store.FindAsync(person, ct) is null)
        {
            return Refused.Nobody;
        }

        await store.SetAbsenceAsync(person, new Absence(who, from, until), now, By(user), ct);
        return null;
    }

    public Task BackAsync(ClaimsPrincipal user, PersonRef person, CancellationToken ct) => this.Store(user).SetAbsenceAsync(person, null, time.GetUtcNow(), By(user), ct);

    public async Task<(KnownPerson? Person, Refused? Refused)> SaveAsync(ClaimsPrincipal user, string person, PersonRequest request, CancellationToken ct)
    {
        var groups = new List<GroupRef>();
        foreach (var text in request.Groups ?? [])
        {
            if (!Names.TryGroup(text, out var group))
            {
                return (null, Refused.Invalid($"\"{text}\" isn't a group. Write provider:id, such as local:data-owners."));
            }

            groups.Add(group);
        }

        if (!Names.TryPerson(person, out var who) || (who.Provider == SignInStore.Local && !Passwords.IsName(who.Id)))
        {
            return (null, Refused.Invalid("The id has to be a person, such as local:anna: small letters, digits and . _ @ -"));
        }

        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 200 || (request.Email is not null && !MimeKit.MailboxAddress.TryParse(request.Email, out _)))
        {
            return (null, Refused.Invalid("A person needs a name of at most 200 characters, and email has to be an address."));
        }

        var store = this.Store(user);
        if (who == user.Actor().Person && !groups.Any(signIn.Administrators.Contains) && (await store.FindAsync(who, ct))!.Seat.Groups.Any(g => signIn.Administrators.Contains(g) && !groups.Contains(g)))
        {
            return (null, new Refused(409, "yourself", "You would stop being an administrator. Ask another one to do this."));
        }

        return await store.SaveAsync(new KnownPerson(new Seat(who, groups), request.Name.Trim(), request.Email), time.GetUtcNow(), By(user), ct)
            ? (await store.FindAsync(who, ct), null)
            : (null, new Refused(409, "erased", "Somebody with this id was erased. Use another one: whoever gets it would also get their history."));
    }

    /// <summary>Switches somebody off. They can't decide any more, so for the open tasks that name them it is looked up again who does.</summary>
    /// <param name="user">Who does it.</param>
    /// <param name="person">Whom.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The tasks that still name them, because their type does: somebody has to change it, or hand them over.</returns>
    public async Task<(IReadOnlyList<Guid> StillNamedBy, Refused? Refused)> SwitchOffAsync(ClaimsPrincipal user, string person, CancellationToken ct)
    {
        var (tenant, now) = (user.FindFirstValue(Access.TenantClaim)!, time.GetUtcNow());
        if (!Names.TryPerson(person, out var who))
        {
            return ([], Refused.Nobody);
        }

        if (who == user.Actor().Person)
        {
            return ([], Refused.Yourself);
        }

        if (!await this.Store(user).SwitchAsync(who, true, now, By(user), ct))
        {
            return ([], Refused.Nobody);
        }

        var store = new TaskStore(database, tenant);
        var stillNamed = new List<Guid>();
        foreach (var id in await store.NamingAsync(who, 1000, ct))
        {
            try
            {
                await Refresher.RefreshAsync(catalog, database, tenant, (await store.ReadAsync(id, ct))!, null, RefreshReason.PersonLeft, user.Actor().Person, now, ct);
            }
            catch (TypeException e)
            {
                logger.LogWarning("Who decides about task {Task} couldn't be looked up again: {Why}", id, e.Message);
            }

            if ((await store.ReadAsync(id, ct))!.Task is { HasEnded: false } task && task.Who.People.Contains(who))
            {
                stillNamed.Add(id);
            }
        }

        return (stillNamed, null);
    }

    public async Task<Refused?> SwitchOnAsync(ClaimsPrincipal user, string person, CancellationToken ct)
        => Names.TryPerson(person, out var who) && await this.Store(user).SwitchAsync(who, false, time.GetUtcNow(), By(user), ct) ? null : Refused.Nobody;

    /// <summary>Erases somebody. They are switched off first, so that their open tasks don't wait for nobody.</summary>
    /// <param name="user">Who does it.</param>
    /// <param name="person">Whom.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>As for switching off.</returns>
    public async Task<(IReadOnlyList<Guid> StillNamedBy, Refused? Refused)> EraseAsync(ClaimsPrincipal user, string person, CancellationToken ct)
    {
        var (stillNamed, refused) = await this.SwitchOffAsync(user, person, ct);
        return refused is null && Names.TryPerson(person, out var who) && !await this.Store(user).EraseAsync(who, time.GetUtcNow(), By(user), ct) ? ([], Refused.Nobody) : (stillNamed, refused);
    }

    /// <summary>Makes a link with which somebody chooses a password.</summary>
    /// <param name="user">Who invites.</param>
    /// <param name="person">Whom.</param>
    /// <param name="here">Where this service is, if the settings don't say.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The link, and until when it works.</returns>
    public async Task<(string? Link, DateTimeOffset Until, Refused? Refused)> InviteAsync(ClaimsPrincipal user, string person, Uri here, CancellationToken ct)
    {
        if (!signIn.Accounts || !Names.TryPerson(person, out var who) || who.Provider != SignInStore.Local || !Passwords.IsName(who.Id) || await this.Store(user).FindAsync(who, ct) is not { SwitchedOff: false })
        {
            return (null, default, new Refused(404, "notFound", "There is nobody with this id who could have a password here."));
        }

        var now = time.GetUtcNow();
        var token = await signInStore.InviteAsync(user.FindFirstValue(Access.TenantClaim)!, who.Id, now, InvitationLength, By(user), ct);
        return (PeopleRoutes.Welcome(signIn.PublicUrl ?? here, token), now + InvitationLength, null);
    }

    private static string By(ClaimsPrincipal user) => Names.Of(user.Actor().Person);
}
