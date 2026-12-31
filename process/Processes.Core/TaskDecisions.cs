// <copyright file="TaskDecisions.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Core;

using System.Collections.Generic;
using System.Linq;

/// <summary>What came of a command: events to store, none if there was nothing to do, or a refusal.</summary>
/// <param name="Events">What happened.</param>
/// <param name="Refused">Why nothing happened; <c>null</c>: it wasn't refused.</param>
public sealed record Result(IReadOnlyList<TaskEvent> Events, Refusal? Refused = null)
{
    /// <summary>Gets the result of a wish that was fulfilled already.</summary>
    public static Result Nothing { get; } = new([]);
}

/// <summary>Why something can't be done.</summary>
/// <param name="Kind">The reason, for programs.</param>
/// <param name="Text">The reason, for people.</param>
public sealed record Refusal(RefusalKind Kind, string Text);

/// <summary>Why something can't be done.</summary>
public enum RefusalKind
{
    /// <summary>It is over.</summary>
    Ended,

    /// <summary>An earlier one has to be decided first.</summary>
    Queued,

    /// <summary>They aren't asked.</summary>
    NotAsked,

    /// <summary>They asked for it themselves.</summary>
    IsTheAsker,

    /// <summary>They answered already, or their deputy did.</summary>
    AlreadyAnswered,

    /// <summary>There is no such answer.</summary>
    UnknownOutcome,

    /// <summary>A reason is needed.</summary>
    ReasonMissing,

    /// <summary>What was sent makes no sense.</summary>
    Invalid,
}

/// <summary>
/// All rules about tasks. Each method looks at a task and a wish and says what happens; none changes anything, and none knows the time or a
/// database.
/// </summary>
public static class TaskDecisions
{
    /// <summary>The longest comment.</summary>
    public const int LongestComment = 4000;

    /// <summary>Lets people decide, when nothing earlier is in the way.</summary>
    /// <param name="task">The task.</param>
    /// <param name="now">The time.</param>
    /// <returns>What happens.</returns>
    public static Result Open(TaskState task, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.HasEnded ? Ended(task) : task.Status == TaskStatus.Open ? Result.Nothing : new Result([new TaskOpened(now)]);
    }

    /// <summary>Takes somebody's answer.</summary>
    /// <param name="task">The task.</param>
    /// <param name="actor">Who answers.</param>
    /// <param name="outcome">The answer.</param>
    /// <param name="comment">Their reason.</param>
    /// <param name="now">The time.</param>
    /// <param name="onBehalfOf">For whom; <c>null</c>: for themselves if they are asked, otherwise for the first one they stand in for.</param>
    /// <returns>What happens. The same answer again is fine and does nothing.</returns>
    public static Result Answer(TaskState task, Actor actor, string outcome, string? comment, DateTimeOffset now, PersonRef? onBehalfOf = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(actor);
        var mine = task.Answers.FirstOrDefault(a => a.By == actor.Person && a.Counts);
        if (mine?.Outcome == outcome && (onBehalfOf is null || onBehalfOf == mine.For))
        {
            return Result.Nothing;
        }

        if (NotOpen(task) is { } closed)
        {
            return closed;
        }

        if (task.Rules.Outcomes.FirstOrDefault(o => o.Key == outcome) is not { } chosen)
        {
            return No(RefusalKind.UnknownOutcome, $"There is no answer “{outcome}”.");
        }

        comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
        if (comment is null && chosen.NeedsReason)
        {
            return No(RefusalKind.ReasonMissing, "Give a reason first, so that everyone understands why.");
        }

        if (comment?.Length > LongestComment)
        {
            return No(RefusalKind.Invalid, $"A comment can have {LongestComment} characters.");
        }

        if (task.Rules.NotTheAsker && actor.Person == task.Asker)
        {
            return No(RefusalKind.IsTheAsker, "You asked for this yourself, so other people have to decide.");
        }

        if (mine is not null)
        {
            return No(RefusalKind.AlreadyAnswered, mine.Round < task.Round ? "You decided about this before. Now others are asked." : "You answered already. Each person counts once.");
        }

        var (seat, refused) = SeatFor(task, actor, onBehalfOf);
        if (seat is null)
        {
            return refused!;
        }

        var answered = new TaskAnswered(now, actor.Person, seat.Person, outcome, comment, actor.Verified);
        var after = task.Apply(answered);
        return new Result([answered, .. chosen.Agrees ? Enough(after, now) : Rejected(after, outcome, now)]);
    }

    /// <summary>Adds a comment, also after the task has ended.</summary>
    /// <param name="task">The task.</param>
    /// <param name="by">Who.</param>
    /// <param name="text">The comment.</param>
    /// <param name="now">The time.</param>
    /// <returns>What happens.</returns>
    public static Result Comment(TaskState task, PersonRef by, string text, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(task);
        return string.IsNullOrWhiteSpace(text) ? No(RefusalKind.Invalid, "Write something first.")
            : text.Trim().Length > LongestComment ? No(RefusalKind.Invalid, $"A comment can have {LongestComment} characters.")
            : new Result([new TaskCommented(now, by, text.Trim())]);
    }

    /// <summary>Gives somebody's place to somebody else.</summary>
    /// <param name="task">The task.</param>
    /// <param name="actor">Who does it.</param>
    /// <param name="to">Who gets it.</param>
    /// <param name="now">The time.</param>
    /// <returns>What happens.</returns>
    public static Result HandOver(TaskState task, Actor actor, Seat to, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(to);
        if (NotOpen(task) is { } closed)
        {
            return closed;
        }

        var (seat, refused) = SeatFor(task, actor, null);
        if (seat is null)
        {
            return refused!;
        }

        if (task.Rules.NotTheAsker && to.Person == task.Asker)
        {
            return No(RefusalKind.IsTheAsker, "They asked for this themselves, so they can’t decide.");
        }

        return to.Person == seat.Person || task.Who.Includes(to) || task.HasAnswered(to.Person)
            ? No(RefusalKind.Invalid, "They are asked already, or have answered.")
            : new Result([new TaskHandedOver(now, actor.Person, seat.Person, to.Person)]);
    }

    /// <summary>
    /// Uses the newest rules about who is asked, for a task that has been open for a while. What is decided, the answers there are and what
    /// follows a rejection stay as they were.
    /// </summary>
    /// <param name="task">The task.</param>
    /// <param name="rules">The newest rules, with people looked up.</param>
    /// <param name="typeVersion">The version they are from.</param>
    /// <param name="reason">What caused it.</param>
    /// <param name="by">Who caused it.</param>
    /// <param name="isStillAsked">For each answer that counts: whether its owner is asked by these rules. Only needed when answers are checked again.</param>
    /// <param name="now">The time.</param>
    /// <returns>What happens. It can decide the task, when fewer have to agree than before.</returns>
    public static Result Refresh(
        TaskState task,
        TaskRules rules,
        int typeVersion,
        RefreshReason reason,
        PersonRef? by,
        Func<PersonRef, bool> isStillAsked,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(isStillAsked);
        if (task.HasEnded)
        {
            return Ended(task);
        }

        if (typeVersion < task.PeopleVersion)
        {
            return No(RefusalKind.Invalid, "These rules are older than the ones it follows.");
        }

        if (TaskRulesCheck.Check(rules).FirstOrDefault(p => !p.IsWarning) is { } problem)
        {
            return No(RefusalKind.Invalid, problem.Text);
        }

        var dropped = rules.RecheckAnswers ? task.Counting.Select(a => a.For).Where(p => !isStillAsked(p)).ToList() : [];
        var refreshed = new TaskPeopleRefreshed(now, reason, by, typeVersion, rules, dropped);
        var after = task.Apply(refreshed);
        var same = dropped.Count == 0 && after.Who == task.Who && after.Need == task.Need && after.Rules.Late == task.Rules.Late && after.PeopleVersion == task.PeopleVersion;

        // On a schedule, looking and finding nothing new is noted too: the time of the last look counts from it.
        return same && reason != RefreshReason.Schedule ? Result.Nothing : new Result([refreshed, .. task.Status == TaskStatus.Open ? Enough(after, now) : []]);
    }

    /// <summary>Does what is due without anybody acting: reminds, and asks others when it is late.</summary>
    /// <param name="task">The task.</param>
    /// <param name="now">The time.</param>
    /// <returns>What happens.</returns>
    public static Result Tick(TaskState task, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.Status != TaskStatus.Open || task.RemindAt is not { } at || now < at || task.Reminders >= WhenLate.MostReminders)
        {
            return Result.Nothing;
        }

        return task.Rules.Late.AlsoAsk is { IsEmpty: false } others && task.Who.And(others) != task.Who
            ? new Result([new TaskAlsoAsked(now, others), new TaskReminded(now)])
            : new Result([new TaskReminded(now)]);
    }

    /// <summary>Withdraws a task that isn't needed any more.</summary>
    /// <param name="task">The task.</param>
    /// <param name="by">Who; <c>null</c>: a system.</param>
    /// <param name="reason">Why.</param>
    /// <param name="now">The time.</param>
    /// <returns>What happens. Withdrawing it again is fine and does nothing.</returns>
    public static Result Withdraw(TaskState task, PersonRef? by, string reason, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.Status == TaskStatus.Withdrawn ? Result.Nothing : task.HasEnded ? Ended(task) : new Result([new TaskWithdrawn(now, by, reason)]);
    }

    /// <summary>Lets a newer task take the place of this one.</summary>
    /// <param name="task">The task.</param>
    /// <param name="newer">The newer one.</param>
    /// <param name="now">The time.</param>
    /// <returns>What happens. Nothing when it has ended: a decision that was made stays.</returns>
    public static Result Replace(TaskState task, Guid newer, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.HasEnded ? Result.Nothing : new Result([new TaskReplaced(now, newer)]);
    }

    /// <summary>Notes that the caller finished the work that the decision allowed, so that the next one about the subject can start.</summary>
    /// <param name="task">The task.</param>
    /// <param name="now">The time.</param>
    /// <returns>What happens. Saying it again is fine and does nothing.</returns>
    public static Result FinishWork(TaskState task, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.WorkFinished ? Result.Nothing
            : task.Status != TaskStatus.Decided ? No(RefusalKind.Invalid, "It isn’t decided, so there is no work to finish.")
            : new Result([new TaskWorkFinished(now)]);
    }

    /// <summary>Notes what came of telling the caller.</summary>
    /// <param name="task">The task.</param>
    /// <param name="result">What came of it.</param>
    /// <param name="text">Why it was given up.</param>
    /// <param name="now">The time.</param>
    /// <returns>What happens. The same again does nothing, and so does giving up what was delivered.</returns>
    public static Result Told(TaskState task, TellResult result, string? text, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(task);
        return !task.HasEnded ? No(RefusalKind.Invalid, "It hasn’t ended, so there is nothing to tell.")
            : task.Told == result || task.Told == TellResult.Delivered ? Result.Nothing
            : new Result([new TaskCallerTold(now, result, text)]);
    }

    // Whose place the actor takes: their own, or that of somebody who is away.
    private static (Seat? Seat, Result? Refused) SeatFor(TaskState task, Actor actor, PersonRef? onBehalfOf)
    {
        var who = task.Who;
        var gave = task.HandedOverBy(actor.Person);
        var seats = new[] { actor.Self }.Concat(actor.StandsInFor).Where(s => onBehalfOf is null || s.Person == onBehalfOf).ToList();
        var asked = seats.Where(s => who.Includes(s) && !task.HandedOverBy(s.Person)).ToList();
        if (asked.Count == 0)
        {
            return (null, No(RefusalKind.NotAsked, gave ? "You handed this to somebody else." : "You aren’t asked about this."));
        }

        // Standing in for whoever asked would be a way around the rule.
        var allowed = asked.Where(s => !task.Rules.NotTheAsker || s.Person != task.Asker).ToList();
        if (allowed.Count == 0)
        {
            return (null, No(RefusalKind.IsTheAsker, "The person you stand in for asked for this, so other people have to decide."));
        }

        return allowed.Find(s => !task.HasAnswered(s.Person)) is { } free
            ? (free, null)
            : (null, No(RefusalKind.AlreadyAnswered, "The answer of the person you stand in for is there already."));
    }

    private static IReadOnlyList<TaskEvent> Enough(TaskState task, DateTimeOffset now)
    {
        var agreed = task.Counting
            .Where(a => task.Rules.Outcomes.Any(o => o.Key == a.Outcome && o.Agrees))
            .GroupBy(a => a.Outcome)
            .Where(g => g.Count() >= task.Need)
            .Select(g => g.Key)
            .FirstOrDefault();
        if (agreed is not null)
        {
            return [new TaskDecided(now, agreed, true)];
        }

        // After a rejection that didn't end it: is agreeing still possible?
        var rejected = task.Counting.LastOrDefault(a => task.Rules.Outcomes.Any(o => o.Key == a.Outcome && !o.Agrees));
        return rejected is not null && task.IsStuck ? [new TaskDecided(now, rejected.Outcome, false)] : [];
    }

    private static IReadOnlyList<TaskEvent> Rejected(TaskState task, string outcome, DateTimeOffset now) => task.Rules.AfterRejection switch
    {
        EndAs e => [new TaskDecided(now, e.Outcome, false)],
        AskOthers o when task.Round <= o.Levels.Count => [new TaskEscalated(now, task.Round + 1)],
        KeepAsking => Enough(task, now),
        _ => [new TaskDecided(now, outcome, false)],
    };

    private static Result? NotOpen(TaskState task)
        => task.HasEnded ? Ended(task) : task.Status == TaskStatus.Queued ? No(RefusalKind.Queued, "An earlier one has to be decided first.") : null;

    private static Result Ended(TaskState task)
    {
        var why = task.Status switch
        {
            TaskStatus.Withdrawn => "It was withdrawn.",
            TaskStatus.Replaced => "A newer one took its place.",
            _ => "It is decided already.",
        };
        return No(RefusalKind.Ended, why);
    }

    private static Result No(RefusalKind kind, string text) => new([], new Refusal(kind, text));
}
