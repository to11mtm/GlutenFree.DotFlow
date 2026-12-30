// <copyright file="RandomTasksTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests;

using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Processes.Core;
using static Processes.Tests.Cast;

/// <summary>Whatever people do and in whatever order: the promises hold.</summary>
public sealed class RandomTasksTests
{
    private static readonly PersonRef[] Everybody = [Anna, Tom, Priya, Lukas, Sam];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void ThePromisesHold(int part)
    {
        for (var seed = part * 10_000; seed < (part * 10_000) + 2_500; seed++)
        {
            Run(seed);
        }
    }

    private static void Run(int seed)
    {
        var random = new Random(seed);
        var story = new Story(SomeRules(random), asker: Pick(random, Everybody), open: random.Next(5) > 0);
        for (var i = 0; i < 25; i++)
        {
            story.Now += TimeSpan.FromHours(random.Next(40));
            var before = story.Task;
            var result = Act(random, story);
            var after = story.Task;

            if (result.Refused is not null)
            {
                Promise(result.Events.Count == 0, seed, "what is refused changes nothing");
            }

            if (before.HasEnded)
            {
                Promise(result.Events.All(e => e is TaskCommented or TaskWorkFinished or TaskCallerTold), seed, "what has ended stays");
                Promise(after.Status == before.Status && after.Outcome == before.Outcome, seed, "what has ended keeps its result");
            }

            Check(seed, story, before, after);
        }

        // The store keeps text. A task read from it is the same task.
        var stored = story.Events.Select(TaskEventJson.Write).ToList();
        var again = TaskState.From(stored.Select(s => TaskEventJson.Read(s.Name, s.Json)));
        (again.Status, again.Outcome, again.Round, again.Version, again.Need, again.DueAt, again.NextAt).Should()
            .Be((story.Task.Status, story.Task.Outcome, story.Task.Round, story.Task.Version, story.Task.Need, story.Task.DueAt, story.Task.NextAt), $"seed {seed}");
        again.Answers.Should().Equal(story.Task.Answers);
        again.Who.Should().Be(story.Task.Who);
    }

    private static void Check(int seed, Story story, TaskState before, TaskState task)
    {
        if (task.Rules.NotTheAsker)
        {
            Promise(!task.Answers.Any(a => a.By == task.Asker || a.For == task.Asker), seed, "whoever asked never decides");
        }

        var counting = task.Counting.ToList();
        Promise(counting.DistinctBy(a => a.By).Count() == counting.Count, seed, "a person counts once");
        Promise(counting.DistinctBy(a => a.For).Count() == counting.Count, seed, "a place counts once");
        if (task.Status == TaskStatus.Decided && before.Status != TaskStatus.Decided)
        {
            if (task.Agreed)
            {
                Promise(counting.Count(a => a.Outcome == task.Outcome) >= task.Need, seed, "enough agreed");
            }
            else
            {
                Promise(task.Answers.Any(a => a.Outcome == "reject"), seed, "somebody rejected it");
            }
        }

        if (task.Status == TaskStatus.Open)
        {
            Promise(!counting.GroupBy(a => a.Outcome).Any(g => g.Key != "reject" && g.Count() >= task.Need), seed, "it is decided as soon as enough agree");
        }

        Promise(story.Events.Count == task.Version, seed, "every event counts");
    }

    // Millions of these: building a message for each would take most of the time.
    private static void Promise(bool holds, int seed, string what)
    {
        if (!holds)
        {
            Assert.Fail($"seed {seed}: {what}");
        }
    }

    private static Result Act(Random random, Story story)
    {
        var actor = As(Pick(random, Everybody), [.. Everybody.Where(_ => random.Next(6) == 0)]);
        switch (random.Next(12))
        {
            case 0:
                return story.Tick();
            case 1:
                return story.Do(t => TaskDecisions.HandOver(t, actor, new Seat(Pick(random, Everybody), []), story.Now));
            case 2:
                return story.Refresh(SomeRules(random), story.Task.PeopleVersion + random.Next(-1, 2), (RefreshReason)random.Next(5), _ => random.Next(2) == 0);
            case 3:
                return story.Do(t => TaskDecisions.Open(t, story.Now));
            case 4 when random.Next(2) == 0:
                return story.Do(t => TaskDecisions.Told(t, (TellResult)random.Next(3), null, story.Now));
            case 4 when random.Next(8) == 0:
                return story.Do(t => TaskDecisions.Withdraw(t, null, "x", story.Now));
            case 5 when random.Next(8) == 0:
                return story.Do(t => TaskDecisions.Replace(t, Guid.NewGuid(), story.Now));
            case 6:
                return story.Do(t => random.Next(2) == 0 ? TaskDecisions.Comment(t, actor.Person, "x", story.Now) : TaskDecisions.FinishWork(t, story.Now));
            default:
                return story.Answer(actor, Pick(random, ["approve", "approve", "less", "reject", "nonsense"]), onBehalfOf: random.Next(4) == 0 ? Pick(random, Everybody) : null);
        }
    }

    private static TaskRules SomeRules(Random random)
    {
        while (true)
        {
            var people = Everybody.OrderBy(_ => random.Next()).ToArray();
            var first = random.Next(1, 5);
            var rules = new TaskRules
            {
                First = Ask(random.Next(4) == 0 ? null : random.Next(1, 4), people[..first]),
                Outcomes = [new("approve", true), new("less", true), new("reject", false)],
                NotTheAsker = random.Next(4) > 0,
                AfterRejection = random.Next(4) switch
                {
                    0 => new EndAs("other"),
                    1 => new AskOthers([Ask(1, people[first..])]),
                    2 => new KeepAsking(),
                    _ => new EndIt(),
                },
                Late = new WhenLate(random.Next(2) == 0 ? Audience.Of(Pick(random, Everybody)) : null),
                RefreshEvery = random.Next(3) == 0 ? TimeSpan.FromDays(1) : null,
                RecheckAnswers = random.Next(2) == 0,
            };
            if (TaskRulesCheck.Check(rules).All(p => p.IsWarning))
            {
                return rules;
            }
        }
    }

    private static T Pick<T>(Random random, IReadOnlyList<T> from) => from[random.Next(from.Count)];
}
