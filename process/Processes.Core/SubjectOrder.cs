// <copyright file="SubjectOrder.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Core;

using System.Collections.Generic;
using System.Linq;

/// <summary>A task about a subject, as far as the others about it care.</summary>
/// <param name="Id">The task.</param>
/// <param name="Task">Its state.</param>
public sealed record SubjectTask(Guid Id, TaskState Task);

/// <summary>What happens to a new task, and to others because of it.</summary>
/// <param name="Start">What becomes of the new one.</param>
/// <param name="Replaces">The older ones whose place it takes.</param>
/// <param name="Other">The one that is in the way, or that is newer.</param>
public sealed record SubjectPlan(SubjectStart Start, IReadOnlyList<Guid> Replaces, Guid? Other = null);

/// <summary>What becomes of a new task.</summary>
public enum SubjectStart
{
    /// <summary>People can decide at once.</summary>
    Opens,

    /// <summary>It waits for its turn.</summary>
    Waits,

    /// <summary>A newer one is there already: it came too late.</summary>
    IsReplaced,

    /// <summary>There is one already, and there can be only one.</summary>
    Refused,

    /// <summary>A later one was started already, so its turn is over.</summary>
    TooLate,

    /// <summary>The type doesn't say what to do with tasks about one subject.</summary>
    NotSaid,
}

/// <summary>
/// Keeps tasks about the same subject in order, or lets the newest one win. The caller holds a lock on the subject, so that two tasks can't
/// both be first.
/// </summary>
public static class SubjectOrder
{
    /// <summary>Says what happens when a task arrives.</summary>
    /// <param name="rule">The rule of the type.</param>
    /// <param name="hasSubject">Whether the new task has a subject.</param>
    /// <param name="order">Its place, if the caller says it.</param>
    /// <param name="others">All tasks of this type about the subject, also ended ones that still matter.</param>
    /// <returns>The plan.</returns>
    public static SubjectPlan Arrive(SameSubject rule, bool hasSubject, long? order, IReadOnlyList<SubjectTask> others)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(others);
        if (!hasSubject || rule.Rule == SubjectRule.SideBySide)
        {
            return new SubjectPlan(SubjectStart.Opens, []);
        }

        var open = others.Where(o => !o.Task.HasEnded).ToList();
        switch (rule.Rule)
        {
            case SubjectRule.NewestOnly:
                // Messages can overtake each other: an old one that arrives late must not replace a newer one, decided or not.
                var newer = order is null ? null : others.Where(o => o.Task.Order > order && o.Task.Status is not (TaskStatus.Withdrawn or TaskStatus.Replaced)).MaxBy(o => o.Task.Order);
                return newer is not null
                    ? new SubjectPlan(SubjectStart.IsReplaced, [], newer.Id)
                    : new SubjectPlan(SubjectStart.Opens, [.. open.Select(o => o.Id)]);
            case SubjectRule.InOrder:
                var later = order is null ? null : others.FirstOrDefault(o => o.Task.Order > order && (o.Task.Status is TaskStatus.Open or TaskStatus.Decided));
                if (later is not null)
                {
                    return new SubjectPlan(SubjectStart.TooLate, [], later.Id);
                }

                var before = others.FirstOrDefault(o => HoldsUp(rule, o.Task));
                return before is null ? new SubjectPlan(SubjectStart.Opens, []) : new SubjectPlan(SubjectStart.Waits, [], before.Id);
            case SubjectRule.OneAtATime:
                return open.Count == 0 ? new SubjectPlan(SubjectStart.Opens, []) : new SubjectPlan(SubjectStart.Refused, [], open[0].Id);
            default:
                return new SubjectPlan(SubjectStart.NotSaid, []);
        }
    }

    /// <summary>Says which task is next, after one about the subject changed.</summary>
    /// <param name="rule">The rule of the type.</param>
    /// <param name="all">All tasks of this type about the subject.</param>
    /// <returns>The one to open; <c>null</c>: none, or it isn't its turn.</returns>
    public static Guid? Next(SameSubject rule, IReadOnlyList<SubjectTask> all)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(all);
        return rule.Rule != SubjectRule.InOrder || all.Any(o => o.Task.Status != TaskStatus.Queued && HoldsUp(rule, o.Task))
            ? null
            : Waiting(all).FirstOrDefault()?.Id;
    }

    /// <summary>Says which tasks have to be withdrawn because one before them was rejected.</summary>
    /// <param name="rule">The rule of the type.</param>
    /// <param name="ended">The task that ended.</param>
    /// <param name="all">All tasks of this type about the subject.</param>
    /// <returns>Those that wait behind it.</returns>
    public static IReadOnlyList<Guid> StoppedBy(SameSubject rule, TaskState ended, IReadOnlyList<SubjectTask> all)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(ended);
        return rule is { Rule: SubjectRule.InOrder, StopAfterRejection: true } && ended is { Status: TaskStatus.Decided, Agreed: false }
            ? [.. Waiting(all).Select(o => o.Id)]
            : [];
    }

    // An order the caller gave comes first; those without one follow in the order they came.
    private static IEnumerable<SubjectTask> Waiting(IReadOnlyList<SubjectTask> all)
        => all.Where(o => o.Task.Status == TaskStatus.Queued).OrderBy(o => o.Task.Order ?? long.MaxValue).ThenBy(o => o.Task.CreatedAt).ThenBy(o => o.Id);

    private static bool HoldsUp(SameSubject rule, TaskState task)
        => !task.HasEnded || (rule.WaitForTheWork && task is { Status: TaskStatus.Decided, Agreed: true, WorkFinished: false });
}
