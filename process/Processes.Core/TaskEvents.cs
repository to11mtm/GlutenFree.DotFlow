// <copyright file="TaskEvents.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Core;

using System.Collections.Generic;

/// <summary>Something that happened to a task. Events are never changed; the task's state is made from them.</summary>
/// <remarks>They are stored: a property can be added with a default, but never renamed or given another meaning (see <see cref="TaskEventJson"/>).</remarks>
/// <param name="At">When.</param>
public abstract record TaskEvent(DateTimeOffset At);

/// <summary>Somebody asked for a decision.</summary>
/// <param name="At">When.</param>
/// <param name="Asker">Who asked; <c>null</c>: a system that didn't say for whom.</param>
/// <param name="Type">The type of the task.</param>
/// <param name="TypeVersion">Its version.</param>
/// <param name="Rules">Its rules.</param>
/// <param name="Subject">What it is about, if others can be about the same.</param>
/// <param name="Order">Its place among those, if the caller says it; otherwise the order they came in counts.</param>
/// <param name="Content">The fingerprint of what is decided.</param>
public sealed record TaskCreated(DateTimeOffset At, PersonRef? Asker, string Type, int TypeVersion, TaskRules Rules, string? Subject, long? Order, string Content) : TaskEvent(At);

/// <summary>People can decide now.</summary>
/// <param name="At">When.</param>
public sealed record TaskOpened(DateTimeOffset At) : TaskEvent(At);

/// <summary>Somebody answered.</summary>
/// <param name="At">When.</param>
/// <param name="By">Who.</param>
/// <param name="For">Whose answer it is; the same person, or somebody who is away.</param>
/// <param name="Outcome">The answer.</param>
/// <param name="Comment">Their reason.</param>
/// <param name="Verified">Whether they had signed in.</param>
public sealed record TaskAnswered(DateTimeOffset At, PersonRef By, PersonRef For, string Outcome, string? Comment, bool Verified) : TaskEvent(At);

/// <summary>Somebody wrote a comment.</summary>
/// <param name="At">When.</param>
/// <param name="By">Who.</param>
/// <param name="Text">The comment.</param>
public sealed record TaskCommented(DateTimeOffset At, PersonRef By, string Text) : TaskEvent(At);

/// <summary>Somebody gave their place to somebody else.</summary>
/// <param name="At">When.</param>
/// <param name="By">Who did it.</param>
/// <param name="From">Whose place it was.</param>
/// <param name="To">Who has it now.</param>
public sealed record TaskHandedOver(DateTimeOffset At, PersonRef By, PersonRef From, PersonRef To) : TaskEvent(At);

/// <summary>After a rejection others decide.</summary>
/// <param name="At">When.</param>
/// <param name="Round">The new round; the first is 1.</param>
public sealed record TaskEscalated(DateTimeOffset At, int Round) : TaskEvent(At);

/// <summary>It was looked up again who is asked.</summary>
/// <param name="At">When.</param>
/// <param name="Reason">What caused it.</param>
/// <param name="By">Who caused it; <c>null</c>: nobody, it was time or a new version.</param>
/// <param name="TypeVersion">The version that says who is asked now.</param>
/// <param name="Rules">The rules it says that in.</param>
/// <param name="Dropped">Whose answers don't count any more.</param>
public sealed record TaskPeopleRefreshed(DateTimeOffset At, RefreshReason Reason, PersonRef? By, int TypeVersion, TaskRules Rules, IReadOnlyList<PersonRef> Dropped) : TaskEvent(At);

/// <summary>It was late, so others are asked too.</summary>
/// <param name="At">When.</param>
/// <param name="Who">The others.</param>
public sealed record TaskAlsoAsked(DateTimeOffset At, Audience Who) : TaskEvent(At);

/// <summary>Those asked were reminded.</summary>
/// <param name="At">When.</param>
public sealed record TaskReminded(DateTimeOffset At) : TaskEvent(At);

/// <summary>It is decided.</summary>
/// <param name="At">When.</param>
/// <param name="Outcome">What.</param>
/// <param name="Agrees">Whether it lets things go on.</param>
public sealed record TaskDecided(DateTimeOffset At, string Outcome, bool Agrees) : TaskEvent(At);

/// <summary>The caller finished the work that the decision allowed.</summary>
/// <param name="At">When.</param>
public sealed record TaskWorkFinished(DateTimeOffset At) : TaskEvent(At);

/// <summary>It isn't needed any more.</summary>
/// <param name="At">When.</param>
/// <param name="By">Who withdrew it; <c>null</c>: the system that asked, or a rejection before it.</param>
/// <param name="Reason">Why.</param>
public sealed record TaskWithdrawn(DateTimeOffset At, PersonRef? By, string Reason) : TaskEvent(At);

/// <summary>A newer task about the same subject took its place.</summary>
/// <param name="At">When.</param>
/// <param name="Newer">The other task.</param>
public sealed record TaskReplaced(DateTimeOffset At, Guid Newer) : TaskEvent(At);

/// <summary>The caller was told how it ended, or couldn't be.</summary>
/// <param name="At">When.</param>
/// <param name="Result">What came of it.</param>
/// <param name="Text">Why it was given up.</param>
public sealed record TaskCallerTold(DateTimeOffset At, TellResult Result, string? Text = null) : TaskEvent(At);

/// <summary>What came of telling the caller.</summary>
public enum TellResult
{
    /// <summary>It has the answer.</summary>
    Delivered,

    /// <summary>It doesn't wait any more: its run is over.</summary>
    NobodyWaits,

    /// <summary>It couldn't be reached, or didn't want the answer. An administrator has to look.</summary>
    GivenUp,
}

/// <summary>What caused a refresh.</summary>
public enum RefreshReason
{
    /// <summary>A person asked for it.</summary>
    Person,

    /// <summary>The system that asked for the decision wants it.</summary>
    Caller,

    /// <summary>A new version of the type was published.</summary>
    NewVersion,

    /// <summary>It was time.</summary>
    Schedule,

    /// <summary>Somebody who was asked left.</summary>
    PersonLeft,
}
