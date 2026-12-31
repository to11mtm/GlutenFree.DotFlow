// <copyright file="TaskDecisionsTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests;

using System.Linq;
using FluentAssertions;
using Processes.Core;
using static Processes.Tests.Cast;

/// <summary>Who may decide, when enough people did, and what a rejection does.</summary>
public sealed class TaskDecisionsTests
{
    [Fact]
    public void OneIsEnough_WhenOneIsNeeded()
    {
        var story = new Story(Rules(Ask(1, Anna, Tom)));

        story.Answer(As(Anna), "approve", null).Refused.Should().BeNull();

        story.Task.Should().Match<TaskState>(t => t.Status == TaskStatus.Decided && t.Agreed && t.Outcome == "approve");
        story.Answer(As(Tom), "approve").Refused!.Kind.Should().Be(RefusalKind.Ended);
    }

    [Fact]
    public void TwoOfMany_MeansTwoPeople()
    {
        var story = new Story(Rules(Ask(2, Anna, Tom, Priya)));

        story.Answer(As(Anna), "approve");
        story.Answer(As(Anna), "approve").Should().Be(Result.Nothing);
        story.Answer(As(Anna, Tom), "approve", onBehalfOf: Tom).Refused!.Kind.Should().Be(RefusalKind.AlreadyAnswered);
        story.Task.Status.Should().Be(TaskStatus.Open);

        story.Answer(As(Tom), "approve");
        story.Task.Status.Should().Be(TaskStatus.Decided);
    }

    [Fact]
    public void All_LeavesOutWhoeverAsked()
    {
        var story = new Story(Rules(Ask(null, Anna, Tom, Sam)), asker: Sam);

        story.Task.Need.Should().Be(2);
        story.Answer(As(Anna), "approve");
        story.Answer(As(Tom), "approve");
        story.Task.Status.Should().Be(TaskStatus.Decided);
    }

    [Fact]
    public void WhoeverAsked_CantDecide_NotAsADeputyEither_AndNobodyCanForThem()
    {
        var story = new Story(Rules(Ask(1, Anna, Tom, Sam)), asker: Sam);

        story.Answer(As(Sam), "approve").Refused!.Kind.Should().Be(RefusalKind.IsTheAsker);
        story.Answer(As(Sam, Anna), "approve").Refused!.Kind.Should().Be(RefusalKind.IsTheAsker);
        story.Answer(As(Priya, Sam), "approve").Refused!.Kind.Should().Be(RefusalKind.IsTheAsker);
        story.Do(t => TaskDecisions.HandOver(t, As(Anna), new Seat(Sam, []), Start)).Refused!.Kind.Should().Be(RefusalKind.IsTheAsker);
        story.Events.Should().HaveCount(2);
    }

    [Fact]
    public void WhoeverAsked_CanDecide_WhenTheTypeAllowsIt()
    {
        var story = new Story(Rules(Ask(1, Sam)) with { NotTheAsker = false }, asker: Sam);

        story.Answer(As(Sam), "approve");
        story.Task.Status.Should().Be(TaskStatus.Decided);
    }

    [Fact]
    public void ADeputy_TakesOnePlace_AndHistoryHasBothNames()
    {
        var story = new Story(Rules(Ask(2, Anna, Tom)));

        story.Answer(As(Priya, Anna), "approve").Events[0].Should().BeEquivalentTo(new { By = Priya, For = Anna });
        story.Answer(As(Anna), "approve").Refused!.Kind.Should().Be(RefusalKind.AlreadyAnswered, "her deputy answered for her");
        story.Answer(As(Priya, Anna, Tom), "approve", onBehalfOf: Tom).Refused!.Kind.Should().Be(RefusalKind.AlreadyAnswered, "one person counts once");
    }

    [Fact]
    public void ADeputy_WhoIsAskedToo_AnswersForThemselvesFirst()
        => new Story(Rules(Ask(1, Anna, Tom))).Answer(As(Tom, Anna), "approve").Events[0].Should().BeEquivalentTo(new { By = Tom, For = Tom });

    [Fact]
    public void GroupsCount_AsTheyAreNow()
    {
        var story = new Story(Rules(new Asked(Audience.Of(Approvers), 1, TimeSpan.FromDays(1))));

        story.Answer(As(Anna), "approve").Refused!.Kind.Should().Be(RefusalKind.NotAsked);
        story.Answer(InGroup(Anna, Approvers), "approve").Refused.Should().BeNull();
    }

    [Theory]
    [InlineData("maybe", "x", RefusalKind.UnknownOutcome)]
    [InlineData("reject", " ", RefusalKind.ReasonMissing)]
    public void AnAnswerThatMakesNoSense_IsRefused(string outcome, string comment, RefusalKind kind)
        => new Story(Rules(Ask(1, Anna))).Answer(As(Anna), outcome, comment).Refused!.Kind.Should().Be(kind);

    [Fact]
    public void ARejection_EndsIt_ByDefault_WithItsReason()
    {
        var story = new Story(Rules(Ask(2, Anna, Tom, Priya)));
        story.Answer(As(Anna), "approve");

        story.Answer(As(Tom), "reject", "Wrong file");

        story.Events.OfType<TaskAnswered>().Last().Comment.Should().Be("Wrong file");
        story.Task.Should().Match<TaskState>(t => t.Status == TaskStatus.Decided && !t.Agreed && t.Outcome == "reject");
    }

    [Fact]
    public void ARejection_CanEndItAnotherWay()
    {
        var story = new Story(Rules(Ask(1, Anna), new EndAs("manual-review")));
        story.Answer(As(Anna), "reject");
        story.Task.Should().Match<TaskState>(t => t.Outcome == "manual-review" && !t.Agreed);
    }

    [Fact]
    public void ARejection_CanAskOthers_LevelByLevel()
    {
        var story = new Story(Rules(Ask(1, Anna, Tom), new AskOthers([Ask(1, Priya), Ask(1, Lukas)])));
        story.Now += TimeSpan.FromDays(1);

        story.Answer(As(Anna), "reject");
        story.Task.Should().Match<TaskState>(t => t.Status == TaskStatus.Open && t.Round == 2);
        story.Task.DueAt.Should().Be(story.Now + TimeSpan.FromDays(2), "the others get their own time");
        story.Answer(As(Anna), "reject").Should().Be(Result.Nothing, "it is the same answer again");
        story.Answer(As(Anna), "approve").Refused!.Text.Should().Contain("Now others are asked");
        story.Answer(As(Tom), "approve").Refused!.Kind.Should().Be(RefusalKind.NotAsked);

        story.Answer(As(Priya), "reject");
        story.Task.Round.Should().Be(3);
        story.Answer(As(Lukas), "approve");
        story.Task.Should().Match<TaskState>(t => t.Status == TaskStatus.Decided && t.Agreed);
        story.Task.Answers.Should().HaveCount(3, "every answer stays in the history");
    }

    [Fact]
    public void ARejection_ByTheLastLevel_EndsIt()
    {
        var story = new Story(Rules(Ask(1, Anna), new AskOthers([Ask(1, Priya)])));
        story.Answer(As(Anna), "reject");
        story.Answer(As(Priya), "reject");
        story.Task.Should().Match<TaskState>(t => t.Status == TaskStatus.Decided && t.Outcome == "reject");
    }

    [Fact]
    public void ApprovalsBeforeAnEscalation_DontCountAfterIt()
    {
        var story = new Story(Rules(Ask(2, Anna, Tom, Sam), new AskOthers([Ask(2, Priya, Lukas)])), asker: new PersonRef("x", "y"));
        story.Answer(As(Anna), "approve");
        story.Answer(As(Tom), "reject");
        story.Answer(As(Priya), "approve");
        story.Task.Status.Should().Be(TaskStatus.Open);
    }

    [Fact]
    public void ARejection_CanBeOutvoted_UntilThatIsImpossible()
    {
        var story = new Story(Rules(Ask(2, Anna, Tom, Priya), new KeepAsking()));
        story.Answer(As(Anna), "reject");
        story.Task.Status.Should().Be(TaskStatus.Open);
        story.Answer(As(Tom), "reject");
        story.Task.Should().Match<TaskState>(t => t.Status == TaskStatus.Decided && t.Outcome == "reject");

        story = new Story(Rules(Ask(2, Anna, Tom, Priya), new KeepAsking()));
        story.Answer(As(Anna), "reject");
        story.Answer(As(Tom), "approve");
        story.Answer(As(Priya), "approve");
        story.Task.Agreed.Should().BeTrue();
    }

    [Fact]
    public void HandingOver_MovesThePlace()
    {
        var story = new Story(Rules(Ask(1, Anna)));
        story.Do(t => TaskDecisions.HandOver(t, As(Anna), new Seat(Tom, []), Start)).Refused.Should().BeNull();

        story.Answer(As(Anna), "approve").Refused!.Text.Should().Contain("handed this to somebody else");
        story.Do(t => TaskDecisions.HandOver(t, As(Tom), new Seat(Anna, []), Start)).Refused.Should().BeNull("it can come back");
        story.Answer(As(Anna), "approve").Refused.Should().BeNull();
    }

    [Fact]
    public void HandingOver_ByAMemberOfAGroup_TakesThemOut()
    {
        var story = new Story(Rules(new Asked(Audience.Of(Approvers), 2, TimeSpan.FromDays(1))));
        story.Do(t => TaskDecisions.HandOver(t, InGroup(Anna, Approvers), new Seat(Tom, []), Start));
        story.Answer(InGroup(Anna, Approvers), "approve").Refused!.Kind.Should().Be(RefusalKind.NotAsked);
        story.Answer(As(Tom), "approve").Refused.Should().BeNull();
    }

    [Fact]
    public void Comments_AreFine_AlsoAfterwards()
    {
        var story = new Story(Rules(Ask(1, Anna)));
        story.Answer(As(Anna), "approve");
        story.Do(t => TaskDecisions.Comment(t, Tom, " Thanks ", Start)).Events.Should().Equal(new TaskCommented(Start, Tom, "Thanks"));
    }

    [Fact]
    public void WithdrawingAndReplacing_DontChangeADecision()
    {
        var story = new Story(Rules(Ask(1, Anna)));
        story.Answer(As(Anna), "approve");
        story.Do(t => TaskDecisions.Replace(t, Guid.NewGuid(), Start)).Should().Be(Result.Nothing);
        story.Do(t => TaskDecisions.Withdraw(t, null, "x", Start)).Refused!.Kind.Should().Be(RefusalKind.Ended);
    }

    [Fact]
    public void WhatCameOfTellingTheCaller_IsNotedOnce_AndADeliveryStays()
    {
        var story = new Story(Rules(Ask(1, Anna)));
        story.Do(t => TaskDecisions.Told(t, TellResult.Delivered, null, Start)).Refused.Should().NotBeNull("it hasn't ended");
        story.Answer(As(Anna), "approve");
        story.Do(t => TaskDecisions.Told(t, TellResult.GivenUp, "404", Start)).Events.Should().ContainSingle();
        story.Do(t => TaskDecisions.Told(t, TellResult.Delivered, null, Start)).Events.Should().ContainSingle("an administrator tried again");
        story.Do(t => TaskDecisions.Told(t, TellResult.Delivered, null, Start)).Should().Be(Result.Nothing);
        story.Do(t => TaskDecisions.Told(t, TellResult.GivenUp, "x", Start)).Should().Be(Result.Nothing);
        story.Task.Told.Should().Be(TellResult.Delivered);
    }

    [Fact]
    public void WhenItIsLate_OthersAreAskedOnce_AndRemindersEnd()
    {
        var story = new Story(Rules(Ask(1, Anna)) with { Late = new WhenLate(Audience.Of(Priya)) });
        story.Tick().Should().Be(Result.Nothing);
        story.Task.NextAt.Should().Be(Start + TimeSpan.FromDays(2));

        story.Now = story.Task.NextAt!.Value;
        story.Tick().Events.Select(e => e.GetType()).Should().Equal(typeof(TaskAlsoAsked), typeof(TaskReminded));
        story.Tick().Should().Be(Result.Nothing);
        while (story.Task.NextAt is { } next)
        {
            story.Now = next;
            story.Tick();
        }

        story.Events.OfType<TaskReminded>().Should().HaveCount(WhenLate.MostReminders);
        story.Events.OfType<TaskAlsoAsked>().Should().ContainSingle();
        story.Answer(As(Priya), "approve").Refused.Should().BeNull();
    }
}
