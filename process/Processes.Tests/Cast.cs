// <copyright file="Cast.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests;

using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Processes.Core;

/// <summary>People and tasks for the tests. The names are those of the mock-up.</summary>
internal static class Cast
{
    public static readonly PersonRef Anna = new("local", "anna");
    public static readonly PersonRef Tom = new("local", "tom");
    public static readonly PersonRef Priya = new("local", "priya");
    public static readonly PersonRef Lukas = new("local", "lukas");
    public static readonly PersonRef Sam = new("local", "sam");
    public static readonly GroupRef Approvers = new("ad", "release-approvers");
    public static readonly DateTimeOffset Start = new(2027, 1, 14, 9, 0, 0, TimeSpan.Zero);

    public static readonly Outcome[] YesOrNo = [new("approve", true), new("reject", false, NeedsReason: true)];

    public static TaskRules Rules(Asked first, AfterRejection? after = null) => new() { First = first, Outcomes = YesOrNo, AfterRejection = after ?? new EndIt() };

    public static Asked Ask(int? need, params PersonRef[] people) => new(Audience.Of(people), need, TimeSpan.FromDays(2));

    public static Actor As(PersonRef person, params PersonRef[] standsInFor) => new(new Seat(person, []), [.. standsInFor.Select(p => new Seat(p, []))]);

    public static Actor InGroup(PersonRef person, GroupRef group) => new(new Seat(person, [group]), []);
}

/// <summary>A task with its events, as the store will keep it.</summary>
internal sealed class Story
{
    private readonly List<TaskEvent> events;

    public Story(TaskRules rules, PersonRef? asker = null, string? subject = null, long? order = null, bool open = true, DateTimeOffset? at = null)
    {
        TaskRulesCheck.Check(rules).Should().NotContain(p => !p.IsWarning);
        this.Now = at ?? Cast.Start;
        this.events = [new TaskCreated(this.Now, asker ?? Cast.Sam, "import-approval", 1, rules, subject, order, "sha256:x")];
        if (open)
        {
            this.Do(t => TaskDecisions.Open(t, this.Now));
        }
    }

    public DateTimeOffset Now { get; set; }

    public IReadOnlyList<TaskEvent> Events => this.events;

    public TaskState Task => TaskState.From(this.events);

    public Result Do(Func<TaskState, Result> what)
    {
        var result = what(this.Task);
        this.events.AddRange(result.Events);
        return result;
    }

    public Result Answer(Actor actor, string outcome, string? comment = "because", PersonRef? onBehalfOf = null)
        => this.Do(t => TaskDecisions.Answer(t, actor, outcome, comment, this.Now, onBehalfOf));

    public Result Refresh(TaskRules rules, int version = 2, RefreshReason reason = RefreshReason.NewVersion, Func<PersonRef, bool>? asked = null)
        => this.Do(t => TaskDecisions.Refresh(t, rules, version, reason, null, asked ?? (_ => true), this.Now));

    public Result Tick() => this.Do(t => TaskDecisions.Tick(t, this.Now));
}
