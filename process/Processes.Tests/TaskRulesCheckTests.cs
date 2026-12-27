// <copyright file="TaskRulesCheckTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests;

using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Processes.Core;
using static Processes.Tests.Cast;

/// <summary>Rules that can't work are found before they are published.</summary>
public sealed class TaskRulesCheckTests
{
    public static TheoryData<string, string> Wrong => new()
    {
        { "nobody", "nobody is named" },
        { "all of a group", "works for people only" },
        { "none needed", "at least one" },
        { "too many", "only 1 are asked" },
        { "asker left out", "too few are left" },
        { "no time", "more than nothing" },
        { "only rejections", "no outcome that agrees" },
        { "same name", "a name of its own" },
        { "no levels", "nobody is named" },
        { "asked twice", "asked again" },
        { "no rejection", "no outcome rejects" },
        { "too often", "more than once a minute" },
        { "not in order", "only make sense for tasks in order" },
    };

    [Theory]
    [MemberData(nameof(Wrong))]
    public void WrongRules_AreNamed(string which, string text)
    {
        var good = Rules(Ask(1, Anna, Tom));
        var day = TimeSpan.FromDays(1);
        var all = new Dictionary<string, TaskRules>
        {
            ["nobody"] = Rules(new Asked(Audience.Nobody, 1, day)),
            ["all of a group"] = Rules(new Asked(Audience.Of(Approvers), null, day)),
            ["none needed"] = Rules(Ask(0, Anna)),
            ["too many"] = Rules(Ask(2, Anna, Anna)),
            ["asker left out"] = Rules(Ask(2, Anna, Tom)),
            ["no time"] = Rules(new Asked(Audience.Of(Anna, Tom), 1, TimeSpan.Zero)),
            ["only rejections"] = good with { Outcomes = [new("no", false)] },
            ["same name"] = good with { Outcomes = [new("a", true), new("a", false)] },
            ["no levels"] = good with { AfterRejection = new AskOthers([]) },
            ["asked twice"] = good with { AfterRejection = new AskOthers([Ask(1, Anna, Priya)]) },
            ["no rejection"] = good with { Outcomes = [new("ok", true)], AfterRejection = new KeepAsking() },
            ["too often"] = good with { RefreshEvery = TimeSpan.FromSeconds(5) },
            ["not in order"] = good with { SameSubject = new SameSubject(SubjectRule.NewestOnly, WaitForTheWork: true) },
        };

        TaskRulesCheck.Check(all[which]).Should().Contain(p => p.Text.Contains(text) && p.IsWarning == (which == "asker left out"));
    }

    [Fact]
    public void AllOfPeople_AndGroupsWithANumber_AreFine()
    {
        TaskRulesCheck.Check(Rules(Ask(null, Anna, Tom))).Should().BeEmpty();
        TaskRulesCheck.Check(Rules(new Asked(Audience.Of(Approvers), 2, TimeSpan.FromDays(1)))).Should().BeEmpty();
    }
}
