// <copyright file="WaitTypeOptions.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Execution;

using System;
using System.Collections.Generic;
using System.Linq;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;

/// <summary>The types of waits that the server's settings define (section <c>Waits:Types</c>, by name). The UI can't change them.</summary>
public sealed class WaitTypeOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Waits";

    /// <summary>Gets or sets the types.</summary>
    public Dictionary<string, WaitTypeRules> Types { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Throws when a type can't work.</summary>
    public void ThrowIfInvalid()
    {
        foreach (var (id, rules) in this.Types)
        {
            if (WaitTypeRules.ProblemsOf(id, rules) is { Count: > 0 } problems)
            {
                throw new InvalidOperationException($"{SectionName}:Types:{id}: {string.Join(" ", problems)}");
            }
        }
    }
}

/// <summary>The rules of a type, in the server's settings and in the API.</summary>
public sealed class WaitTypeRules
{
    private const int MaxNameLength = 200;
    private const int MostNames = 200;

    private static readonly string[] KnownWays = { WaitWays.Address, WaitWays.Api };

    /// <summary>Gets or sets what people see; without one, the type's name.</summary>
    public string? DisplayName { get; set; }

    /// <summary>Gets or sets the roles that may answer.</summary>
    public List<string>? Roles { get; set; }

    /// <summary>Gets or sets the callers that may answer, by id.</summary>
    public List<string>? Callers { get; set; }

    /// <summary>Gets or sets the ways an answer can come. Without any: <see cref="WaitType.DefaultWays"/>.</summary>
    public List<string>? Ways { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a new approval takes the own reference of an older one, which ends as replaced. Otherwise the
    /// new one fails.
    /// </summary>
    public bool Replaces { get; set; }

    /// <summary>Says what is wrong with a type.</summary>
    /// <param name="id">Its name.</param>
    /// <param name="rules">Its rules.</param>
    /// <returns>One sentence for each problem.</returns>
    public static IReadOnlyList<string> ProblemsOf(string id, WaitTypeRules? rules)
    {
        var problems = new List<string>();
        if (!WaitTypeId.IsValid(id))
        {
            problems.Add($"The name needs {WaitTypeId.Rule}.");
        }

        if (rules is null)
        {
            return problems;
        }

        if (rules.DisplayName is { } name && (name.Length > MaxNameLength || name.Any(char.IsControl)))
        {
            problems.Add($"The display name can have {MaxNameLength} characters, and no control characters.");
        }

        var names = (rules.Roles ?? new()).Concat(rules.Callers ?? new()).ToList();
        if (names.Any(n => string.IsNullOrWhiteSpace(n) || n.Length > MaxNameLength || n != n.Trim() || n.Any(char.IsControl)))
        {
            problems.Add($"Each role and caller needs 1 to {MaxNameLength} characters, without spaces around it and without control characters.");
        }

        if (names.Count > MostNames)
        {
            problems.Add($"A type can name {MostNames} roles and callers.");
        }

        if (rules.Ways is { Count: 0 })
        {
            problems.Add("Without a way nobody could answer.");
        }

        if (rules.Ways?.Find(w => !KnownWays.Contains(w, StringComparer.Ordinal)) is { } unknown)
        {
            problems.Add($"'{unknown}' is not a way to answer. There are: {string.Join(", ", KnownWays)}.");
        }

        return problems;
    }

    /// <summary>Makes the type.</summary>
    /// <param name="id">Its name.</param>
    /// <param name="fromSettings">Whether it is from the server's settings.</param>
    /// <returns>The type.</returns>
    public WaitType ToType(string id, bool fromSettings)
    {
        var responders = (this.Roles ?? new()).Select(r => new WaitResponder(WaitResponderKinds.Role, r))
            .Concat((this.Callers ?? new()).Select(c => new WaitResponder(WaitResponderKinds.Caller, c)))
            .Distinct()
            .ToList();
        return new WaitType(
            id,
            string.IsNullOrWhiteSpace(this.DisplayName) ? null : this.DisplayName.Trim(),
            responders,
            this.Ways?.Distinct(StringComparer.Ordinal).ToList() ?? WaitType.DefaultWays(responders.Count > 0),
            fromSettings)
        {
            Replaces = this.Replaces,
        };
    }
}
