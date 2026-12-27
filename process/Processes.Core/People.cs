// <copyright file="People.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Core;

using System.Collections.Generic;
using System.Linq;

/// <summary>A person, as the sign-in provider knows them. Names and addresses are kept elsewhere, so that they can be erased.</summary>
/// <param name="Provider">Where the id comes from, such as <c>local</c> or <c>ad</c>.</param>
/// <param name="Id">The id there. It never changes, unlike a name.</param>
public sealed record PersonRef(string Provider, string Id);

/// <summary>A group, as the sign-in provider knows it.</summary>
/// <param name="Provider">Where the id comes from.</param>
/// <param name="Id">The id there.</param>
public sealed record GroupRef(string Provider, string Id);

/// <summary>Those who are asked. Who belongs to a group is looked up when somebody acts, never stored here.</summary>
/// <param name="People">People by name.</param>
/// <param name="Groups">Groups.</param>
public sealed record Audience(IReadOnlyList<PersonRef> People, IReadOnlyList<GroupRef> Groups)
{
    /// <summary>Gets nobody.</summary>
    public static Audience Nobody { get; } = new([], []);

    /// <summary>Gets a value indicating whether nobody is asked.</summary>
    public bool IsEmpty => this.People.Count == 0 && this.Groups.Count == 0;

    /// <summary>Makes an audience of people.</summary>
    /// <param name="people">The people.</param>
    /// <returns>The audience.</returns>
    public static Audience Of(params PersonRef[] people) => new(people, []);

    /// <summary>Makes an audience of groups.</summary>
    /// <param name="groups">The groups.</param>
    /// <returns>The audience.</returns>
    public static Audience Of(params GroupRef[] groups) => new([], groups);

    /// <summary>Adds others.</summary>
    /// <param name="other">Who is added.</param>
    /// <returns>Both, each once.</returns>
    public Audience And(Audience other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new([.. this.People.Union(other.People)], [.. this.Groups.Union(other.Groups)]);
    }

    /// <summary>Says whether somebody is asked, by name or through a group.</summary>
    /// <param name="seat">Who.</param>
    /// <returns>Whether they are.</returns>
    public bool Includes(Seat seat)
    {
        ArgumentNullException.ThrowIfNull(seat);
        return this.People.Contains(seat.Person) || this.Groups.Any(seat.Groups.Contains);
    }

    /// <summary>Compares by content.</summary>
    /// <param name="other">The other one.</param>
    /// <returns>Whether the same are asked, in any order.</returns>
    public bool Equals(Audience? other)
        => other is not null && this.People.ToHashSet().SetEquals(other.People) && this.Groups.ToHashSet().SetEquals(other.Groups);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(this.People.Count, this.Groups.Count);
}

/// <summary>A person with the groups they are in now.</summary>
/// <param name="Person">The person.</param>
/// <param name="Groups">Their groups.</param>
public sealed record Seat(PersonRef Person, IReadOnlyCollection<GroupRef> Groups);

/// <summary>Whoever does something.</summary>
/// <param name="Self">The one who signed in.</param>
/// <param name="StandsInFor">Those who are away and named this person as their deputy.</param>
/// <param name="Verified">Whether they really signed in; <c>false</c> on an installation without sign-in.</param>
public sealed record Actor(Seat Self, IReadOnlyList<Seat> StandsInFor, bool Verified = true)
{
    /// <summary>Gets the person.</summary>
    public PersonRef Person => this.Self.Person;
}
