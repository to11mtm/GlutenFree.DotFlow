// <copyright file="Story.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests;

using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Processes.Core;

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
