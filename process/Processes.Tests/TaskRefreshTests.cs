// <copyright file="TaskRefreshTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests;

using System.Linq;
using FluentAssertions;
using Processes.Core;
using static Processes.Tests.Cast;

/// <summary>Looking up again who decides, for tasks that are open for long.</summary>
public sealed class TaskRefreshTests
{
    [Fact]
    public void NewPeople_CanDecide_AndOldOnesCant()
    {
        var story = new Story(Rules(Ask(1, Anna)));

        story.Refresh(Rules(Ask(1, Tom))).Refused.Should().BeNull();

        story.Answer(As(Anna), "approve").Refused!.Kind.Should().Be(RefusalKind.NotAsked);
        story.Answer(As(Tom), "approve").Refused.Should().BeNull();
        story.Task.TypeVersion.Should().Be(1, "what people see stays as it was");
        story.Task.PeopleVersion.Should().Be(2);
    }

    [Fact]
    public void WhatCanBeAnswered_AndWhatARejectionDoes_StayAsTheyWere()
    {
        var story = new Story(Rules(Ask(1, Anna)));
        story.Refresh(Rules(Ask(1, Tom), new EndAs("other")) with { Outcomes = [new("yes", true), new("no", false)], NotTheAsker = false });

        story.Answer(As(Tom), "yes").Refused!.Kind.Should().Be(RefusalKind.UnknownOutcome);
        story.Task.Rules.NotTheAsker.Should().BeTrue();
        story.Answer(As(Tom), "reject");
        story.Task.Outcome.Should().Be("reject");
    }

    [Fact]
    public void AnswersThatWereGiven_StayValid_ByDefault()
    {
        var story = new Story(Rules(Ask(2, Anna, Tom, Priya)));
        story.Answer(As(Anna), "approve");
        story.Refresh(Rules(Ask(2, Tom, Priya, Lukas)), asked: p => p != Anna);
        story.Answer(As(Lukas), "approve");
        story.Task.Status.Should().Be(TaskStatus.Decided);
    }

    [Fact]
    public void AnswersCanBeCheckedAgain()
    {
        var strict = Rules(Ask(2, Tom, Priya, Lukas)) with { RecheckAnswers = true };
        var story = new Story(Rules(Ask(2, Anna, Tom, Priya)));
        story.Answer(As(Anna), "approve");

        story.Refresh(strict, asked: p => p != Anna).Events.Should().ContainSingle().Which.As<TaskPeopleRefreshed>().Dropped.Should().Equal(Anna);

        story.Answer(As(Lukas), "approve");
        story.Task.Status.Should().Be(TaskStatus.Open, "Anna's answer doesn't count any more");
        story.Task.Answers.Should().HaveCount(2, "but it stays in the history");
    }

    [Fact]
    public void WhenFewerHaveToAgree_TheAnswersThereCanBeEnough()
    {
        var story = new Story(Rules(Ask(2, Anna, Tom)) with { NotTheAsker = false });
        story.Answer(As(Anna), "approve");
        story.Refresh(Rules(Ask(1, Anna, Tom))).Events.Last().Should().BeOfType<TaskDecided>();
    }

    [Fact]
    public void AfterAnEscalation_TheRightLevelIsRefreshed()
    {
        var story = new Story(Rules(Ask(1, Anna), new AskOthers([Ask(1, Priya)])));
        story.Answer(As(Anna), "reject");

        story.Refresh(Rules(Ask(1, Tom), new AskOthers([Ask(1, Lukas)])));

        story.Answer(As(Tom), "approve").Refused!.Kind.Should().Be(RefusalKind.NotAsked);
        story.Answer(As(Lukas), "approve").Refused.Should().BeNull();
    }

    [Fact]
    public void NothingNew_IsNotNoted_ExceptOnSchedule()
    {
        var rules = Rules(Ask(1, Anna)) with { RefreshEvery = TimeSpan.FromDays(1) };
        var story = new Story(rules);
        story.Task.NextAt.Should().Be(Start + TimeSpan.FromDays(1));

        story.Refresh(rules, 1, RefreshReason.Person).Should().Be(Result.Nothing);
        story.Now = Start + TimeSpan.FromDays(1);
        story.Refresh(rules, 1, RefreshReason.Schedule).Events.Should().ContainSingle();
        story.Task.RefreshAt.Should().Be(Start + TimeSpan.FromDays(2));
    }

    [Fact]
    public void OlderRules_AndRulesThatCantWork_AreRefused()
    {
        var story = new Story(Rules(Ask(1, Anna)));
        story.Refresh(Rules(Ask(1, Tom)), 3);
        story.Refresh(Rules(Ask(1, Anna)), 2).Refused!.Kind.Should().Be(RefusalKind.Invalid);
        story.Refresh(Rules(new Asked(Audience.Nobody, 1, TimeSpan.FromDays(1))), 4).Refused!.Text.Should().Contain("nobody is named");
    }

    [Fact]
    public void ATaskWithNobodyLeft_SaysSo_AndARefreshHelps()
    {
        var story = new Story(Rules(Ask(1, Anna, Sam)), asker: Sam);
        story.Task.IsStuck.Should().BeFalse();
        story = new Story(Rules(Ask(2, Anna, Sam)) with { Late = new WhenLate(Audience.Of(Tom)) }, asker: Sam);
        story.Task.IsStuck.Should().BeTrue();
        story.Refresh(Rules(Ask(1, Anna, Tom)));
        story.Task.IsStuck.Should().BeFalse();
    }

    [Fact]
    public void ALaterRefresh_CanNameWhoToAskWhenItIsLate()
    {
        var story = new Story(Rules(Ask(1, Anna)));
        story.Now = Start + TimeSpan.FromDays(2);
        story.Tick();
        story.Refresh(Rules(Ask(1, Anna)) with { Late = new WhenLate(Audience.Of(Priya)) });
        story.Now += TimeSpan.FromDays(1);
        story.Tick().Events.Should().ContainItemsAssignableTo<TaskEvent>().And.Contain(e => e is TaskAlsoAsked);
    }
}
