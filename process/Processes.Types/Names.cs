// <copyright file="Names.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Types;

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using Processes.Core;

/// <summary>How people, groups and times are written in files and in the API.</summary>
public static partial class Names
{
    /// <summary>Reads a person, such as <c>local:anna</c>.</summary>
    /// <param name="text">The text.</param>
    /// <param name="person">The person.</param>
    /// <returns>Whether it is one.</returns>
    public static bool TryPerson(string? text, [NotNullWhen(true)] out PersonRef? person)
    {
        person = Split(text) is var (provider, id) && id is not null ? new PersonRef(provider, id) : null;
        return person is not null;
    }

    /// <summary>Reads a group, such as <c>ad:release-approvers</c>.</summary>
    /// <param name="text">The text.</param>
    /// <param name="group">The group.</param>
    /// <returns>Whether it is one.</returns>
    public static bool TryGroup(string? text, [NotNullWhen(true)] out GroupRef? group)
    {
        group = Split(text) is var (provider, id) && id is not null ? new GroupRef(provider, id) : null;
        return group is not null;
    }

    /// <summary>Writes a person.</summary>
    /// <param name="person">The person.</param>
    /// <returns>The text.</returns>
    public static string Of(PersonRef person) => $"{person.Provider}:{person.Id}";

    /// <summary>Writes a group.</summary>
    /// <param name="group">The group.</param>
    /// <returns>The text.</returns>
    public static string Of(GroupRef group) => $"{group.Provider}:{group.Id}";

    /// <summary>Reads a time such as <c>2d 6h</c>, <c>30m</c> or <c>1.5h</c>.</summary>
    /// <param name="text">The text.</param>
    /// <param name="time">The time.</param>
    /// <returns>Whether it is one, longer than nothing and not longer than ten years.</returns>
    public static bool TryTime(string? text, out TimeSpan time)
    {
        time = TimeSpan.Zero;
        if (text is null || text.Length > 40 || TimePattern().Match(text.Trim()) is not { Success: true } match)
        {
            return false;
        }

        double Part(string name) => match.Groups[name] is { Success: true } g ? double.Parse(g.Value, CultureInfo.InvariantCulture) : 0;
        var hours = (Part("d") * 24) + Part("h") + (Part("m") / 60);
        if (hours is <= 0 or > 24 * 3660)
        {
            return false;
        }

        time = TimeSpan.FromHours(hours);
        return true;
    }

    private static (string Provider, string? Id) Split(string? text)
    {
        var at = text?.IndexOf(':', StringComparison.Ordinal) ?? -1;
        return at > 0 && at < text!.Length - 1 && text.Length <= 300 && !text.Contains('\0', StringComparison.Ordinal) && ProviderPattern().IsMatch(text[..at])
            ? (text[..at], text[(at + 1)..])
            : (string.Empty, null);
    }

    [GeneratedRegex(@"\A(?=[0-9])(?:(?<d>[0-9]{1,6}(?:\.[0-9]{1,6})?)d)? ?(?:(?<h>[0-9]{1,6}(?:\.[0-9]{1,6})?)h)? ?(?:(?<m>[0-9]{1,6}(?:\.[0-9]{1,6})?)m)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex TimePattern();

    [GeneratedRegex(@"\A[a-z][a-z0-9-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProviderPattern();
}
