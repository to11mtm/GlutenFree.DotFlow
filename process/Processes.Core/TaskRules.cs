// <copyright file="TaskRules.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Core;

using System.Collections.Generic;
using System.Linq;

/// <summary>What a type of task says about deciding. A task keeps the rules it started with, except for who is asked.</summary>
public sealed record TaskRules
{
    /// <summary>Gets who is asked first.</summary>
    public required Asked First { get; init; }

    /// <summary>Gets the answers there are.</summary>
    public required IReadOnlyList<Outcome> Outcomes { get; init; }

    /// <summary>Gets a value indicating whether whoever asked can't decide, not even as somebody's deputy.</summary>
    public bool NotTheAsker { get; init; } = true;

    /// <summary>Gets what a rejection does.</summary>
    public AfterRejection AfterRejection { get; init; } = new EndIt();

    /// <summary>Gets what happens when nobody decides in time.</summary>
    public WhenLate Late { get; init; } = new();

    /// <summary>Gets how a task gets along with others about the same subject.</summary>
    public SameSubject SameSubject { get; init; } = new();

    /// <summary>Gets how often who is asked is looked up again; <c>null</c>: only when somebody asks for it.</summary>
    public TimeSpan? RefreshEvery { get; init; }

    /// <summary>Gets a value indicating whether an answer stops counting when a refresh finds that its author isn't asked any more.</summary>
    public bool RecheckAnswers { get; init; }
}

/// <summary>Who is asked, how many have to agree, and by when.</summary>
/// <param name="Who">Those asked.</param>
/// <param name="Need">How many have to agree; <c>null</c>: all of them, which works for people but not for groups.</param>
/// <param name="Within">How long they have.</param>
public sealed record Asked(Audience Who, int? Need, TimeSpan Within);

/// <summary>An answer that can be given.</summary>
/// <param name="Key">Its name for programs.</param>
/// <param name="Agrees">Whether it lets things go on; otherwise it is a rejection.</param>
/// <param name="NeedsReason">Whether a comment is required.</param>
public sealed record Outcome(string Key, bool Agrees, bool NeedsReason = false);

/// <summary>What a rejection does.</summary>
public abstract record AfterRejection;

/// <summary>It ends the task. This is the default.</summary>
public sealed record EndIt : AfterRejection;

/// <summary>It ends the task with another outcome, so that the caller can take another way.</summary>
/// <param name="Outcome">The outcome, such as <c>manual-review</c>.</param>
public sealed record EndAs(string Outcome) : AfterRejection;

/// <summary>Others decide instead, level by level. A rejection by the last level ends the task.</summary>
/// <param name="Levels">Who is asked next, in order.</param>
public sealed record AskOthers(IReadOnlyList<Asked> Levels) : AfterRejection;

/// <summary>The others can still agree. The task ends when that isn't possible any more.</summary>
public sealed record KeepAsking : AfterRejection;

/// <summary>What happens when nobody decides in time.</summary>
/// <param name="AlsoAsk">Who is asked too; <c>null</c>: nobody.</param>
/// <param name="RemindEvery">How often to remind after that; <c>null</c>: once a day.</param>
public sealed record WhenLate(Audience? AlsoAsk = null, TimeSpan? RemindEvery = null)
{
    /// <summary>The most reminders for one round.</summary>
    public const int MostReminders = 10;
}

/// <summary>How a task gets along with others of the same type about the same subject.</summary>
/// <param name="Rule">The rule; <see cref="SubjectRule.NotSaid"/> refuses a task that has a subject.</param>
/// <param name="WaitForTheWork">In order only: the next one waits until the caller says that its work is finished, not only until the decision.</param>
/// <param name="StopAfterRejection">In order only: when one is rejected, those waiting behind it are withdrawn.</param>
public sealed record SameSubject(SubjectRule Rule = SubjectRule.NotSaid, bool WaitForTheWork = false, bool StopAfterRejection = false);

/// <summary>What to do with a second task about the same subject.</summary>
public enum SubjectRule
{
    /// <summary>The type doesn't say. Guessing could load an old file or skip a step, so such a task is refused.</summary>
    NotSaid,

    /// <summary>They have nothing to do with each other.</summary>
    SideBySide,

    /// <summary>Only the newest counts: it replaces an open one.</summary>
    NewestOnly,

    /// <summary>All count, one after the other.</summary>
    InOrder,

    /// <summary>There can be only one at a time: a second one is refused.</summary>
    OneAtATime,
}

/// <summary>Something about rules that their author should know.</summary>
/// <param name="Text">What, in words for whoever wrote them.</param>
/// <param name="IsWarning">Whether they can be published all the same.</param>
public sealed record RuleProblem(string Text, bool IsWarning = false);

/// <summary>Finds rules that can't work, before a type is published.</summary>
public static class TaskRulesCheck
{
    /// <summary>Checks rules.</summary>
    /// <param name="rules">The rules.</param>
    /// <returns>What is wrong; only warnings when they can be used.</returns>
    public static IReadOnlyList<RuleProblem> Check(TaskRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var problems = new List<RuleProblem>();
        Check(rules.First, "Those asked first", rules, problems);
        if (rules.AfterRejection is AskOthers others)
        {
            if (others.Levels.Count == 0)
            {
                problems.Add(new RuleProblem("After a rejection others should decide, but nobody is named."));
            }

            for (var i = 0; i < others.Levels.Count; i++)
            {
                Check(others.Levels[i], $"Level {i + 1} after a rejection", rules, problems);
            }

            var all = others.Levels.Prepend(rules.First).SelectMany(l => l.Who.People.Distinct()).ToList();
            if (all.Distinct().Count() < all.Count)
            {
                problems.Add(new RuleProblem("Somebody is asked again after a rejection. Each person decides once, so name others."));
            }
        }

        if (!rules.Outcomes.Any(o => o.Agrees))
        {
            problems.Add(new RuleProblem("There is no outcome that agrees."));
        }

        if (rules.Outcomes.Any(o => string.IsNullOrWhiteSpace(o.Key)) || rules.Outcomes.Select(o => o.Key).Distinct(StringComparer.Ordinal).Count() < rules.Outcomes.Count)
        {
            problems.Add(new RuleProblem("Every outcome needs a name of its own."));
        }

        if (rules.AfterRejection is not EndIt && rules.Outcomes.All(o => o.Agrees))
        {
            problems.Add(new RuleProblem("It says what follows a rejection, but no outcome rejects."));
        }

        if (rules.RefreshEvery is { } often && often < TimeSpan.FromMinutes(1))
        {
            problems.Add(new RuleProblem("Looking up who is asked more than once a minute is too often."));
        }

        if (rules.Late.RemindEvery is { } remind && remind < TimeSpan.FromMinutes(1))
        {
            problems.Add(new RuleProblem("Reminding more than once a minute is too often."));
        }

        if (rules.SameSubject.Rule != SubjectRule.InOrder && (rules.SameSubject.WaitForTheWork || rules.SameSubject.StopAfterRejection))
        {
            problems.Add(new RuleProblem("Waiting for the work and stopping after a rejection only make sense for tasks in order."));
        }

        return problems;
    }

    private static void Check(Asked asked, string who, TaskRules rules, List<RuleProblem> problems)
    {
        if (asked.Who.IsEmpty)
        {
            problems.Add(new RuleProblem($"{who}: nobody is named."));
        }
        else if (asked.Need is null && asked.Who.Groups.Count > 0)
        {
            problems.Add(new RuleProblem($"{who}: “all” works for people only, because nobody knows how many a group has. Say how many."));
        }
        else if (asked.Need < 1)
        {
            problems.Add(new RuleProblem($"{who}: at least one has to agree."));
        }
        else if (asked.Who.Groups.Count == 0 && asked.Need > asked.Who.People.Distinct().Count())
        {
            problems.Add(new RuleProblem($"{who}: {asked.Need} have to agree, but only {asked.Who.People.Distinct().Count()} are asked."));
        }
        else if (rules.NotTheAsker && asked.Who.Groups.Count == 0 && asked.Need == asked.Who.People.Distinct().Count() && rules.Late.AlsoAsk is null)
        {
            problems.Add(new RuleProblem($"{who}: when one of them asks, too few are left to decide. Name more people, or somebody to ask when it is late.", IsWarning: true));
        }

        if (asked.Within <= TimeSpan.Zero)
        {
            problems.Add(new RuleProblem($"{who}: the time to decide has to be more than nothing."));
        }
    }
}
