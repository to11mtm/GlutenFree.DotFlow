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

    /// <summary>Gets or sets how messages answer its waits.</summary>
    public List<AnswerRuleInput>? Answers { get; set; }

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

        if (rules.Ways is { Count: 0 } && rules.Answers is not { Count: > 0 })
        {
            problems.Add("Without a way nobody could answer.");
        }

        if (rules.Ways?.Find(w => !KnownWays.Contains(w, StringComparer.Ordinal) && !IsOfAnswer(w, rules.Answers)) is { } unknown)
        {
            problems.Add($"'{unknown}' is not a way to answer. There are: {string.Join(", ", KnownWays)}.");
        }

        var answers = rules.Answers ?? new();
        if (answers.Any(a => a is null || !WaitTypeId.IsValid(a.Source ?? string.Empty) || string.IsNullOrWhiteSpace(a.ReferenceFrom)))
        {
            problems.Add("An answer by message needs its source, and where the reference is (referenceFrom), such as body.reference.");
        }
        else if (answers.GroupBy(a => a.Source, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } twice)
        {
            problems.Add($"The source '{twice.Key}' is there twice.");
        }
        else if (answers.Any(a => string.IsNullOrWhiteSpace(a.YesIf) != string.IsNullOrWhiteSpace(a.NoIf)))
        {
            problems.Add("Say both when an answer is a yes (yesIf) and when it is a no (noIf). Otherwise something unexpected would count as one of them.");
        }
        else if (answers.Any(a => new[] { a.ReferenceFrom, a.OnlyIf, a.AnswerFrom, a.YesIf, a.NoIf }.Any(x => x is { Length: > Workflow.Api.Messages.MessageSourceRules.MaxExpression })))
        {
            problems.Add($"An expression can have {Workflow.Api.Messages.MessageSourceRules.MaxExpression} characters.");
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
        static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var answers = (this.Answers ?? new())
            .Select(a => new AnswerRule(a.Source!, a.ReferenceFrom!.Trim(), Text(a.OnlyIf), Text(a.AnswerFrom), Text(a.YesIf), Text(a.NoIf)))
            .ToList();
        var ways = this.Ways?.Where(w => KnownWays.Contains(w, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal) ?? WaitType.DefaultWays(responders.Count > 0);
        return new WaitType(
            id,
            string.IsNullOrWhiteSpace(this.DisplayName) ? null : this.DisplayName.Trim(),
            responders,
            ways.Concat(answers.Select(a => AnswerRule.WayOf(a.Source))).ToList(),
            fromSettings)
        {
            Replaces = this.Replaces,
            Answers = answers,
        };
    }

    // The API shows the way of each source, and somebody may send back what they got.
    private static bool IsOfAnswer(string way, List<AnswerRuleInput>? answers) => answers?.Exists(a => a is not null && AnswerRule.WayOf(a.Source ?? string.Empty) == way) == true;
}

/// <summary>How messages of a source answer, in the settings and in the API. See <see cref="AnswerRule"/>.</summary>
public sealed class AnswerRuleInput
{
    /// <summary>Gets or sets the source.</summary>
    public string? Source { get; set; }

    /// <summary>Gets or sets where the reference is.</summary>
    public string? ReferenceFrom { get; set; }

    /// <summary>Gets or sets which messages are answers.</summary>
    public string? OnlyIf { get; set; }

    /// <summary>Gets or sets what the run gets.</summary>
    public string? AnswerFrom { get; set; }

    /// <summary>Gets or sets when it is a yes.</summary>
    public string? YesIf { get; set; }

    /// <summary>Gets or sets when it is a no.</summary>
    public string? NoIf { get; set; }
}
