// <copyright file="TaskState.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Core;

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

/// <summary>Where a task is.</summary>
public enum TaskStatus
{
    /// <summary>It waits for an earlier one about the same subject.</summary>
    Queued,

    /// <summary>People can decide.</summary>
    Open,

    /// <summary>It is decided.</summary>
    Decided,

    /// <summary>It isn't needed any more.</summary>
    Withdrawn,

    /// <summary>A newer one took its place.</summary>
    Replaced,
}

/// <summary>An answer that was given.</summary>
/// <param name="By">Who gave it.</param>
/// <param name="For">Whose it is.</param>
/// <param name="Outcome">What.</param>
/// <param name="Round">In which round.</param>
/// <param name="Counts">Whether it still counts.</param>
public sealed record GivenAnswer(PersonRef By, PersonRef For, string Outcome, int Round, bool Counts);

/// <summary>A task as its events made it. Made by <see cref="From"/> only.</summary>
public sealed record TaskState
{
    private static readonly TimeSpan OneDay = TimeSpan.FromDays(1);

    private TaskState(TaskCreated created)
    {
        this.Rules = created.Rules;
        this.Asker = created.Asker;
        this.Type = created.Type;
        this.TypeVersion = created.TypeVersion;
        this.Subject = created.Subject;
        this.Order = created.Order;
        this.Content = created.Content;
        this.CreatedAt = created.At;
    }

    /// <summary>Gets where it is.</summary>
    public TaskStatus Status { get; private init; } = TaskStatus.Queued;

    /// <summary>Gets the rules it follows.</summary>
    public TaskRules Rules { get; private init; }

    /// <summary>Gets who asked.</summary>
    public PersonRef? Asker { get; }

    /// <summary>Gets its type.</summary>
    public string Type { get; }

    /// <summary>Gets the version of the type it started with. What people see comes from this one.</summary>
    public int TypeVersion { get; }

    /// <summary>Gets the version that says who is asked.</summary>
    public int PeopleVersion { get; private init; }

    /// <summary>Gets what it is about.</summary>
    public string? Subject { get; }

    /// <summary>Gets its place among those about the same.</summary>
    public long? Order { get; }

    /// <summary>Gets the fingerprint of what is decided.</summary>
    public string Content { get; }

    /// <summary>Gets when it was created.</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>Gets the round. A rejection can start another one, with other people.</summary>
    public int Round { get; private init; } = 1;

    /// <summary>Gets when this round is late; <c>null</c> while it isn't open.</summary>
    public DateTimeOffset? DueAt { get; private init; }

    /// <summary>Gets the answers of all rounds.</summary>
    public ImmutableList<GivenAnswer> Answers { get; private init; } = [];

    /// <summary>Gets how it was decided.</summary>
    public string? Outcome { get; private init; }

    /// <summary>Gets a value indicating whether it was decided that things go on.</summary>
    public bool Agreed { get; private init; }

    /// <summary>Gets a value indicating whether the caller said that its work is finished.</summary>
    public bool WorkFinished { get; private init; }

    /// <summary>Gets what came of telling the caller; <c>null</c>: nothing yet.</summary>
    public TellResult? Told { get; private init; }

    /// <summary>Gets how many events made it. The next one has this number plus one.</summary>
    public int Version { get; private init; }

    /// <summary>Gets a value indicating whether it can't change any more, except for the caller's work.</summary>
    public bool HasEnded => this.Status is TaskStatus.Decided or TaskStatus.Withdrawn or TaskStatus.Replaced;

    /// <summary>Gets who is asked in this round and how many have to agree.</summary>
    public Asked Now => this.Round == 1 ? this.Rules.First : ((AskOthers)this.Rules.AfterRejection).Levels[this.Round - 2];

    /// <summary>Gets who is asked, with those who got somebody's place and those asked because it was late.</summary>
    public Audience Who
    {
        get
        {
            var who = this.Now.Who;
            foreach (var (from, to) in this.HandedOver)
            {
                // Somebody asked through a group stays in it; their place goes to the other one all the same.
                who = new Audience([.. who.People.Where(p => p != from).Append(to).Distinct()], who.Groups);
            }

            return who.And(this.Extra);
        }
    }

    /// <summary>Gets the answers that count in this round.</summary>
    public IEnumerable<GivenAnswer> Counting => this.Answers.Where(a => a.Round == this.Round && a.Counts);

    /// <summary>
    /// Gets the people who are asked by name and can still answer. With groups there can be more.
    /// </summary>
    public IReadOnlyList<PersonRef> StillAsked
        => [.. this.Who.People.Where(p => !(this.Rules.NotTheAsker && p == this.Asker) && !this.HasAnswered(p))];

    /// <summary>Gets those who can't answer any more: they did, somebody did for them, or they gave their place away.</summary>
    public IReadOnlyList<PersonRef> NotAnyMore
        => [.. this.Answers.Where(a => a.Counts).SelectMany(a => new[] { a.By, a.For }).Concat(this.HandedOver.Select(h => h.From).Where(this.HandedOverBy)).Distinct()];

    /// <summary>Gets how many have to agree.</summary>
    public int Need => this.Now.Need ?? Math.Max(1, this.Now.Who.People.Distinct().Count(p => !(this.Rules.NotTheAsker && p == this.Asker)));

    /// <summary>Gets a value indicating whether too few are left to agree, so that an administrator has to help.</summary>
    public bool IsStuck
        => this.Status == TaskStatus.Open && this.Who.Groups.Count == 0 && this.StillAsked.Count + this.MostAgreed < this.Need;

    /// <summary>Gets when something has to be done without anybody acting: remind, ask others too, or look up who is asked.</summary>
    public DateTimeOffset? NextAt
    {
        get
        {
            if (this.Status != TaskStatus.Open)
            {
                return null;
            }

            var remind = this.Reminders < WhenLate.MostReminders ? this.RemindAt : null;
            var refresh = this.Rules.RefreshEvery is { } often ? this.RefreshedAt + often : null;
            return remind is null ? refresh : refresh is null || remind < refresh ? remind : refresh;
        }
    }

    /// <summary>Gets when to look up again who is asked.</summary>
    public DateTimeOffset? RefreshAt => this.Status == TaskStatus.Open && this.Rules.RefreshEvery is { } often ? this.RefreshedAt + often : null;

    internal DateTimeOffset? RemindAt => this.LastReminder is { } last ? last + (this.Rules.Late.RemindEvery ?? OneDay) : this.DueAt;

    internal int Reminders { get; private init; }

    internal int MostAgreed => this.Counting.Where(a => this.Rules.Outcomes.Any(o => o.Key == a.Outcome && o.Agrees)).GroupBy(a => a.Outcome).Select(g => g.Count()).DefaultIfEmpty(0).Max();

    private DateTimeOffset? LastReminder { get; init; }

    private DateTimeOffset? RefreshedAt { get; init; }

    private Audience Extra { get; init; } = Audience.Nobody;

    private ImmutableList<(PersonRef From, PersonRef To)> HandedOver { get; init; } = [];

    /// <summary>Makes a task from its events.</summary>
    /// <param name="events">All of its events, in order.</param>
    /// <returns>The task.</returns>
    public static TaskState From(IEnumerable<TaskEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        TaskState? state = null;
        foreach (var e in events)
        {
            state = state is null
                ? new TaskState(e as TaskCreated ?? throw new ArgumentException("The first event has to be the creation.", nameof(events))) { Version = 1, PeopleVersion = ((TaskCreated)e).TypeVersion }
                : state.Apply(e);
        }

        return state ?? throw new ArgumentException("A task has at least one event.", nameof(events));
    }

    /// <summary>Applies the next event.</summary>
    /// <param name="e">The event.</param>
    /// <returns>The task after it.</returns>
    public TaskState Apply(TaskEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var next = e switch
        {
            TaskOpened => this with { Status = TaskStatus.Open, DueAt = e.At + this.Now.Within, RefreshedAt = e.At },
            TaskAnswered a => this with { Answers = this.Answers.Add(new GivenAnswer(a.By, a.For, a.Outcome, this.Round, true)) },
            TaskHandedOver h => this with { HandedOver = this.HandedOver.Add((h.From, h.To)) },
            TaskEscalated s => this.StartRound(s),
            TaskPeopleRefreshed r => this.Refresh(r),
            TaskAlsoAsked a => this with { Extra = this.Extra.And(a.Who) },
            TaskReminded => this with { Reminders = this.Reminders + 1, LastReminder = e.At },
            TaskDecided d => this with { Status = TaskStatus.Decided, Outcome = d.Outcome, Agreed = d.Agrees },
            TaskWorkFinished => this with { WorkFinished = true },
            TaskWithdrawn => this with { Status = TaskStatus.Withdrawn },
            TaskReplaced => this with { Status = TaskStatus.Replaced },
            TaskCallerTold t => this with { Told = t.Result },
            TaskCommented => this,
            _ => throw new ArgumentException($"A {e.GetType().Name} can't follow.", nameof(e)),
        };
        return next with { Version = this.Version + 1 };
    }

    /// <summary>Says whether a person's answer is there, given by them or by a deputy, or whether they answered for somebody.</summary>
    /// <param name="person">The person.</param>
    /// <returns>Whether it is.</returns>
    public bool HasAnswered(PersonRef person) => this.Answers.Any(a => a.Counts && (a.By == person || a.For == person));

    // Gave their place away and didn't get it back.
    internal bool HandedOverBy(PersonRef person) => this.HandedOver.FindLastIndex(h => h.From == person) > this.HandedOver.FindLastIndex(h => h.To == person);

    private TaskState StartRound(TaskEscalated e)
    {
        var next = this with { Round = e.Round, Extra = Audience.Nobody, HandedOver = [], Reminders = 0, LastReminder = null };
        return next with { DueAt = e.At + next.Now.Within };
    }

    // Who is asked, how many and whom to ask when it is late come from the newer rules. What can be answered and what follows stays:
    // it was promised to those who already decided.
    private TaskState Refresh(TaskPeopleRefreshed e)
    {
        var levels = (this.Rules.AfterRejection, e.Rules.AfterRejection) switch
        {
            (AskOthers mine, AskOthers theirs) => new AskOthers([.. mine.Levels.Select((l, i) => i < theirs.Levels.Count ? l with { Who = theirs.Levels[i].Who, Need = theirs.Levels[i].Need } : l)]),
            var (mine, _) => mine,
        };
        return this with
        {
            Rules = this.Rules with
            {
                First = this.Rules.First with { Who = e.Rules.First.Who, Need = e.Rules.First.Need },
                AfterRejection = levels,
                Late = e.Rules.Late,
                RefreshEvery = e.Rules.RefreshEvery,
                RecheckAnswers = e.Rules.RecheckAnswers,
            },
            PeopleVersion = e.TypeVersion,
            RefreshedAt = e.At,
            Answers = this.Answers.ConvertAll(a => a.Round == this.Round && e.Dropped.Contains(a.For) ? a with { Counts = false } : a),
        };
    }
}
