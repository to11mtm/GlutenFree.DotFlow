// <copyright file="TaskStoreContract.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests.Store;

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Common;
using LinqToDB.Data;
using LinqToDB.Interceptors;
using Processes.Core;
using Processes.Store;
using static Processes.Tests.Cast;
using TaskStatus = Processes.Core.TaskStatus;

/// <summary>What the store promises, whichever database it is on. Every test uses real connections.</summary>
public abstract class TaskStoreContract
{
    private static readonly GroupRef Finance = new("ad", "finance");
    private static int keys;

    [Fact]
    public async Task ATask_IsReadAsItWasKept()
    {
        var store = new TaskStore(await this.OpenAsync(), "a");
        var task = New(Rules(Ask(1, Anna))) with { Asker = Sam, AnswerTo = "secret", CorrelationId = "c-1", Content = """{ "b": 1.50,  "a": "Größe \u0000" }""" };

        (await store.CreateAsync(task, Start)).Should().Be(new CreateResult(CreateOutcome.Opened, task.Id));

        var read = (await store.ReadAsync(task.Id))!;
        read.Content.Should().Be(task.Content, "it is kept as it was sent");
        (read.Title, read.Summary, read.AnswerTo, read.CorrelationId).Should().Be((task.Title, task.Summary, "secret", "c-1"));
        read.Task.Should().Match<TaskState>(t => t.Status == TaskStatus.Open && t.Asker == Sam && t.Content == task.Fingerprint);
        (await store.ReadAsync(Guid.NewGuid())).Should().BeNull();
    }

    [Fact]
    public async Task TheSameKey_IsTheSameTask_AlsoWhenSentManyTimesAtOnce()
    {
        var store = new TaskStore(await this.OpenAsync(), "a");
        var calls = Enumerable.Range(0, 15).Select(_ => New(Rules(Ask(1, Anna)), key: "same")).ToList();

        var results = await Task.WhenAll(calls.Select(c => Task.Run(() => store.CreateAsync(c, Start))));

        results.Count(r => r.Outcome == CreateOutcome.Opened).Should().Be(1);
        results.Select(r => r.Id).Distinct().Should().ContainSingle();
        (await store.InboxCountAsync(As(Anna))).Should().Be(1);
        (await store.CreateAsync(New(Rules(Ask(1, Anna)), key: "same") with { Content = "{\"other\":1}" }, Start)).Should().Be(new CreateResult(CreateOutcome.KeyInUse, results[0].Id));
        (await store.CreateAsync(New(Rules(Ask(1, Anna)), key: "same") with { Client = "another" }, Start)).Outcome.Should().Be(CreateOutcome.Opened);
    }

    [Fact]
    public async Task WhenManyAnswerAtOnce_ExactlyEnoughCount()
    {
        var store = new TaskStore(await this.OpenAsync(), "a");
        var people = Enumerable.Range(0, 20).Select(i => new PersonRef("local", $"p{i}")).ToArray();
        var task = New(Rules(new Asked(Audience.Of(people), 5, TimeSpan.FromDays(1)))) with { AnswerTo = "x" };
        await store.CreateAsync(task, Start);

        var results = await Task.WhenAll(people.Select(p => Task.Run(() => store.ChangeAsync(task.Id, t => TaskDecisions.Answer(t, As(p), "approve", null, Start), Start))));

        results.Count(r => r.Refused is null).Should().Be(5);
        results.Where(r => r.Refused is not null).Should().OnlyContain(r => r.Refused!.Kind == RefusalKind.Ended);
        var read = (await store.ReadAsync(task.Id))!;
        read.Task.Counting.Should().HaveCount(5);
        read.Events.OfType<TaskDecided>().Should().ContainSingle();
    }

    // The lists are made for speed and could go their own way. The rules say what is right.
    [Fact]
    public async Task TheInbox_ShowsExactlyWhatSomebodyCanDecide()
    {
        var store = new TaskStore(await this.OpenAsync(), "a");
        PersonRef[] all = [Anna, Tom, Priya, Lukas, Sam];
        GroupRef[] groups = [Approvers, Finance, new("local", "finance")];
        var random = new Random(4711);
        T Pick<T>(IReadOnlyList<T> from) => from[random.Next(from.Count)];
        Seat Seat(PersonRef p) => new(p, [.. groups.Where((_, i) => (all.AsSpan().IndexOf(p) + i) % 3 == 0)]);
        Actor Actor() => new(Seat(Pick(all)), [.. all.Where(_ => random.Next(5) == 0).Select(Seat)]);

        var ids = new List<Guid>();
        for (var i = 0; i < 60; i++)
        {
            var named = all.OrderBy(_ => random.Next()).Take(random.Next(1, 4)).ToArray();
            var who = new Audience(named, random.Next(2) == 0 ? [Pick(groups)] : []);
            var rules = Rules(new Asked(who, 1 + (named.Length / 2), TimeSpan.FromDays(1 + random.Next(3))), random.Next(3) == 0 ? new AskOthers([new Asked(Audience.Of(Pick(groups)), 1, TimeSpan.FromDays(1))]) : null)
                with { NotTheAsker = random.Next(3) > 0 };
            var task = New(rules) with { Asker = Pick(all) };
            await store.CreateAsync(task, Start);
            ids.Add(task.Id);
            for (var step = 0; step < 4; step++)
            {
                var (actor, to) = (Actor(), Seat(Pick(all)));
                await store.ChangeAsync(
                    task.Id,
                    t => random.Next(3) == 0 ? TaskDecisions.HandOver(t, actor, to, Start) : TaskDecisions.Answer(t, actor, random.Next(4) == 0 ? "reject" : "approve", "x", Start),
                    Start);
            }
        }

        var states = new Dictionary<Guid, TaskState>();
        foreach (var id in ids)
        {
            states[id] = (await store.ReadAsync(id))!.Task;
        }

        var seen = 0;
        for (var i = 0; i < 40; i++)
        {
            var actor = Actor();
            var right = ids.Where(id => TaskDecisions.Answer(states[id], actor, "approve", null, Start) is { Refused: null, Events.Count: > 0 }).ToList();
            var page = await store.InboxAsync(actor, 200);
            page.Lines.Select(l => l.Id).Should().BeEquivalentTo(right, $"round {i}, {actor.Person.Id} for {string.Join(",", actor.StandsInFor.Select(s => s.Person.Id))}");
            page.Lines.Select(l => l.DueAt).Should().BeInAscendingOrder();
            (await store.InboxCountAsync(actor)).Should().Be(right.Count);
            seen += right.Count;
        }

        seen.Should().BeGreaterThan(100, "otherwise this shows nothing");
    }

    // A query that is remembered must not remember people.
    [Fact]
    public async Task TheInbox_IsForWhoeverAsksNow()
    {
        var store = new TaskStore(await this.OpenAsync(), "a");
        PersonRef[] people = [Anna, Tom, new("local", "o'neil \"x\" -- ö"), new("ad", "anna")];
        var tasks = new Dictionary<PersonRef, Guid>();
        foreach (var person in people)
        {
            var task = New(Rules(Ask(1, person)));
            await store.CreateAsync(task, Start);
            tasks[person] = task.Id;
        }

        (await store.InboxAsync(As(Priya, Priya, Priya))).Lines.Should().BeEmpty("three times the same, to begin with");
        foreach (var a in people)
        {
            foreach (var b in people)
            {
                (await store.InboxAsync(As(Priya, a, b))).Lines.Select(l => l.Id).Should().BeEquivalentTo(new[] { tasks[a], tasks[b] }.Distinct());
            }
        }
    }

    [Fact]
    public async Task Pages_HaveEverythingOnce_AlsoWhenManyAreDueAtTheSameTime()
    {
        var store = new TaskStore(await this.OpenAsync(), "a");
        var ids = new List<Guid>();
        for (var i = 0; i < 23; i++)
        {
            var task = New(Rules(Ask(1, Anna)), at: Start + TimeSpan.FromMilliseconds(i)) with { Asker = Sam };
            await store.CreateAsync(task, Start + TimeSpan.FromHours(i / 6));
            ids.Add(task.Id);
        }

        (await All(after => store.InboxAsync(As(Anna), 5, after))).Should().Equal(ids);
        (await All(after => store.AskedByAsync(Sam, 5, after))).Should().Equal(Enumerable.Reverse(ids));
        await FluentActions.Awaiting(() => store.InboxAsync(As(Anna), 5, "nonsense")).Should().ThrowAsync<ArgumentException>();

        foreach (var id in ids.Take(7))
        {
            await store.ChangeAsync(id, t => TaskDecisions.Answer(t, As(Anna), "approve", null, Start), Start);
        }

        (await All(after => store.AnsweredByAsync(Anna, 5, after))).Should().Equal(ids.Take(7).Reverse());

        static async Task<List<Guid>> All(Func<string?, Task<TaskPage>> page)
        {
            var all = new List<Guid>();
            string? after = null;
            do
            {
                var next = await page(after);
                all.AddRange(next.Lines.Select(l => l.Id));
                after = next.Next;
            }
            while (after is not null);
            return all;
        }
    }

    [Theory]
    [InlineData(SubjectRule.InOrder)]
    [InlineData(SubjectRule.NewestOnly)]
    [InlineData(SubjectRule.OneAtATime)]
    public async Task WhenManyAboutOneSubjectComeAtOnce_OneIsOpen(SubjectRule rule)
    {
        var store = new TaskStore(await this.OpenAsync(), "a");
        var rules = Rules(Ask(1, Anna)) with { SameSubject = new SameSubject(rule) };
        var tasks = Enumerable.Range(1, 15).Select(i => New(rules) with { Subject = "s", Order = i }).ToList();

        var results = await Task.WhenAll(tasks.OrderBy(t => t.Id.GetHashCode()).Select(t => Task.Run(() => store.CreateAsync(t, Start))));

        (await store.InboxAsync(As(Anna))).Lines.Should().ContainSingle();
        if (rule == SubjectRule.NewestOnly)
        {
            (await store.ReadAsync(tasks[^1].Id))!.Task.Status.Should().Be(TaskStatus.Open, "the one with the highest number wins, whenever it came");
        }

        if (rule == SubjectRule.OneAtATime)
        {
            results.Count(r => r.Outcome == CreateOutcome.SubjectInUse).Should().Be(14);
        }
    }

    [Fact]
    public async Task InOrder_OneAfterTheOther_WhoeverDecidesAndHoweverFast()
    {
        var store = new TaskStore(await this.OpenAsync(), "a");
        var rules = Rules(Ask(1, Anna, Tom)) with { SameSubject = new SameSubject(SubjectRule.InOrder) };
        var tasks = Enumerable.Range(1, 8).Select(i => New(rules) with { Subject = "s", Order = i }).ToList();
        foreach (var task in tasks)
        {
            await store.CreateAsync(task, Start);
        }

        var order = new ConcurrentQueue<Guid>();
        await Task.WhenAll(new[] { Anna, Tom }.Select(person => Task.Run(async () =>
        {
            while (await store.InboxAsync(As(person)) is { Lines.Count: > 0 } page)
            {
                foreach (var line in page.Lines)
                {
                    if ((await store.ChangeAsync(line.Id, t => TaskDecisions.Answer(t, As(person), "approve", null, Start), Start)).Refused is null)
                    {
                        order.Enqueue(line.Id);
                    }
                }
            }
        })));

        order.Should().BeEquivalentTo(tasks.Select(t => t.Id));
        foreach (var task in tasks)
        {
            (await store.ReadAsync(task.Id))!.Task.Agreed.Should().BeTrue();
        }
    }

    [Fact]
    public async Task InOrder_ARejection_CanStopTheRest_InOneGo()
    {
        var database = await this.OpenAsync();
        var watcher = new Watcher();
        var store = new TaskStore(database.Watched(watcher), "a");
        var rules = Rules(Ask(1, Anna)) with { SameSubject = new SameSubject(SubjectRule.InOrder, StopAfterRejection: true) };
        var tasks = Enumerable.Range(1, 40).Select(i => New(rules) with { Subject = "s", Order = i, AnswerTo = "x" }).ToList();
        foreach (var task in tasks)
        {
            await store.CreateAsync(task, Start);
        }

        watcher.Count = 0;
        await store.ChangeAsync(tasks[0].Id, t => TaskDecisions.Answer(t, As(Anna), "reject", "no", Start), Start);

        watcher.Count.Should().BeLessThan(20, "39 tasks are stopped together, not one by one");
        (await store.ReadAsync(tasks[^1].Id))!.Task.Status.Should().Be(TaskStatus.Withdrawn);
        (await new PendingWork(database).TakeMessagesAsync(TaskMessages.Answer, 100, TimeSpan.FromMinutes(1), Start)).Should().HaveCount(40, "every caller is told");
    }

    [Fact]
    public async Task InOrder_TheNextOneWaitsForTheWork()
    {
        var store = new TaskStore(await this.OpenAsync(), "a");
        var rules = Rules(Ask(1, Anna)) with { SameSubject = new SameSubject(SubjectRule.InOrder, WaitForTheWork: true) };
        var (first, second) = (New(rules) with { Subject = "s" }, New(rules) with { Subject = "s" });
        await store.CreateAsync(first, Start);
        (await store.CreateAsync(second, Start)).Outcome.Should().Be(CreateOutcome.Queued);

        await store.ChangeAsync(first.Id, t => TaskDecisions.Answer(t, As(Anna), "approve", null, Start), Start);
        (await store.InboxCountAsync(As(Anna))).Should().Be(0);
        await store.ChangeAsync(first.Id, t => TaskDecisions.FinishWork(t, Start), Start);
        (await store.InboxAsync(As(Anna))).Lines.Should().ContainSingle().Which.Id.Should().Be(second.Id);
    }

    [Fact]
    public async Task WhatIsRefused_LeavesNothing()
    {
        var store = new TaskStore(await this.OpenAsync(), "a");
        var task = New(Rules(Ask(1, Anna))) with { Subject = "s" };

        (await store.CreateAsync(task, Start)).Outcome.Should().Be(CreateOutcome.SubjectRuleMissing);
        (await store.ReadAsync(task.Id)).Should().BeNull();
        (await store.CreateAsync(task with { Subject = null }, Start)).Outcome.Should().Be(CreateOutcome.Opened, "its key is free");
        await FluentActions.Awaiting(() => store.CreateAsync(New(Rules(Ask(1, Anna))) with { Subject = "a\0b" }, Start)).Should().ThrowAsync<ArgumentException>();
        (await store.ChangeAsync(Guid.NewGuid(), t => TaskDecisions.Open(t, Start), Start)).Task.Should().BeNull();
    }

    [Fact]
    public async Task Tenants_DontSeeEachOther()
    {
        var database = await this.OpenAsync();
        var (a, b) = (new TaskStore(database, "a"), new TaskStore(database, "b"));
        var task = New(Rules(Ask(1, Anna)), key: "k") with { Asker = Sam };
        await a.CreateAsync(task, Start);

        (await b.ReadAsync(task.Id)).Should().BeNull();
        (await b.InboxCountAsync(As(Anna))).Should().Be(0);
        (await b.AskedByAsync(Sam)).Lines.Should().BeEmpty();
        (await b.NamingAsync(Anna)).Should().BeEmpty();
        (await b.OpenOfTypeAsync(task.Type)).Should().BeEmpty();
        (await b.ChangeAsync(task.Id, t => TaskDecisions.Withdraw(t, null, "x", Start), Start)).Task.Should().BeNull();
        (await b.CreateAsync(New(Rules(Ask(1, Anna)), key: "k") with { Content = "{\"b\":1}" }, Start)).Outcome.Should().Be(CreateOutcome.Opened);
        (await a.NamingAsync(Anna)).Should().Equal(task.Id);
        (await a.OpenOfTypeAsync(task.Type)).Should().Equal(task.Id);
    }

    [Fact]
    public async Task AStuckTask_IsListed_UntilSomebodyCanDecide()
    {
        var store = new TaskStore(await this.OpenAsync(), "a");
        var task = New(Rules(Ask(1, Sam))) with { Asker = Sam };
        await store.CreateAsync(task, Start);
        (await store.StuckAsync()).Lines.Should().ContainSingle();
        await store.ChangeAsync(task.Id, t => TaskDecisions.Refresh(t, Rules(Ask(1, Anna)), 2, RefreshReason.Person, null, _ => true, Start), Start);
        (await store.StuckAsync()).Lines.Should().BeEmpty();
    }

    [Fact]
    public async Task Messages_GoToOneTakerEach_AndComeBackWhenTheyDie()
    {
        var database = await this.OpenAsync();
        var (store, work) = (new TaskStore(database, "a"), new PendingWork(database));
        for (var i = 0; i < 30; i++)
        {
            var task = New(Rules(Ask(1, Anna))) with { AnswerTo = "x" };
            await store.CreateAsync(task, Start);
            await store.ChangeAsync(task.Id, t => TaskDecisions.Answer(t, As(Anna, Tom), "approve", "Fine", Start), Start);
        }

        async Task<List<OutgoingMessage>> TakeAll(DateTimeOffset now)
        {
            var taken = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
            {
                var mine = new List<OutgoingMessage>();
                while (await work.TakeMessagesAsync(TaskMessages.Answer, 4, TimeSpan.FromMinutes(1), now) is { Count: > 0 } some)
                {
                    mine.AddRange(some);
                }

                return mine;
            })));
            return [.. taken.SelectMany(t => t)];
        }

        var first = await TakeAll(Start);
        first.Select(m => m.Id).Should().HaveCount(30).And.OnlyHaveUniqueItems();
        var answer = TaskMessages.Read<AnswerMessage>(first[0].Json);
        answer.Should().Match<AnswerMessage>(a => a.TaskId == first[0].Task && a.Outcome == "approve" && a.Agreed && a.Comment == "Fine");
        answer.By.Should().ContainSingle().Which.Person.Should().Be(Anna);
        (await TakeAll(Start)).Should().BeEmpty("they are taken");

        var again = await TakeAll(Start + TimeSpan.FromMinutes(2));
        again.Should().HaveCount(30).And.OnlyContain(m => m.Attempt == 2);
        await work.SentAsync([.. again.Skip(2).Select(m => m.Id)]);
        await work.FailedAsync(again[0].Id, "down", Start + TimeSpan.FromHours(1));
        await work.FailedAsync(again[1].Id, "gone", null);

        (await TakeAll(Start + TimeSpan.FromHours(2))).Should().ContainSingle().Which.Id.Should().Be(again[0].Id);
        (await work.GivenUpAsync("a", 10)).Should().ContainSingle().Which.Error.Should().Be("gone");
        (await work.GivenUpAsync("b", 10)).Should().BeEmpty();
        (await work.TakeMessagesAsync(TaskMessages.Mail, 100, TimeSpan.FromMinutes(1), Start)).Should().HaveCount(30, "each task was announced once");
    }

    [Fact]
    public async Task OneMessage_BecomesOnePerPerson_OnceAndAllOrNothing()
    {
        var database = await this.OpenAsync();
        var (store, work) = (new TaskStore(database, "a"), new PendingWork(database));
        await store.CreateAsync(New(Rules(Ask(1, Anna))), Start);
        var message = (await work.TakeMessagesAsync(TaskMessages.Mail, 1, TimeSpan.FromMinutes(1), Start)).Should().ContainSingle().Subject;
        TaskMessages.Read<MailMessage>(message.Json).Version.Should().Be(2, "it was made, and then opened");
        for (var at = 1; at <= 2; at++)
        {
            var failing = new PendingWork(database.Watched(new Watcher { FailAt = at }));
            await FluentActions.Awaiting(() => failing.SplitAsync(message, TaskMessages.MailTo, ["1", "2"], Start)).Should().ThrowAsync<InvalidOperationException>();
            (await work.TakeMessagesAsync(TaskMessages.MailTo, 10, TimeSpan.FromMinutes(1), Start)).Should().BeEmpty();
        }

        var split = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => work.SplitAsync(message, TaskMessages.MailTo, ["1", "2", "3"], Start))));
        split.Count(s => s).Should().Be(1);
        (await work.TakeMessagesAsync(TaskMessages.MailTo, 10, TimeSpan.FromMinutes(1), Start)).Select(m => m.Json).Should().BeEquivalentTo("1", "2", "3");
        (await work.TakeMessagesAsync(TaskMessages.Mail, 10, TimeSpan.FromMinutes(1), Start + TimeSpan.FromDays(1))).Should().BeEmpty();
    }

    [Fact]
    public async Task PeopleAndTheirGroups_SurviveTheUpgradeThatBringsSignIn()
    {
        var database = await this.OpenAsync();
        var people = new PeopleStore(database, "a");
        await people.SaveAsync(new KnownPerson(new Seat(Anna, [Finance]), "Anna", "anna@example.com"), Start);
        database.MigrateTo(3);
        await database.MigrateAsync();

        (await people.FindAsync(Anna)).Should().Match<KnownPerson>(p => p.Name == "Anna" && p.Email == "anna@example.com" && p.Seat.Groups.Single() == Finance && !p.SwitchedOff);
        await people.SignedInAsync(new KnownPerson(new Seat(Anna, []), "Anna", null), true, Start);
        (await people.FindAsync(Anna))!.Seat.Groups.Should().Equal([Finance], "an administrator gave it, so a sign-in doesn't take it away");
    }

    [Fact]
    public async Task AnInvitation_IsUsedOnce_AndPasswordTriesAreCounted_HoweverManyComeAtOnce()
    {
        var database = await this.OpenAsync();
        var (signIn, people) = (new SignInStore(database), new PeopleStore(database, "a"));
        var token = await signIn.InviteAsync("a", null, Start, TimeSpan.FromHours(1), "test");
        var used = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => signIn.AcceptAsync(token, new KnownPerson(new Seat(new PersonRef("local", $"p{i}"), [Finance]), "P", null), "hash", Start))));
        var id = used.OfType<PersonRef>().Should().ContainSingle().Subject;
        (await people.ListAsync(10)).Should().ContainSingle().Which.Seat.Groups.Should().Equal(Finance);

        (await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => signIn.BeginTryAsync("a", id.Id, Start))))).Count(h => h is not null).Should().Be(SignInStore.FreeTries);
        (await signIn.BeginTryAsync("a", id.Id, Start + TimeSpan.FromSeconds(29))).Should().BeNull();
        (await signIn.BeginTryAsync("a", id.Id, Start + TimeSpan.FromSeconds(30))).Should().Be("hash");
        (await signIn.BeginTryAsync("a", id.Id, Start + TimeSpan.FromSeconds(89))).Should().BeNull("the pause is twice as long now");
        (await signIn.PasswordWasRightAsync("a", id.Id, "another")).Should().BeFalse("it was changed meanwhile");
        (await signIn.PasswordWasRightAsync("a", id.Id, "hash", "better")).Should().BeTrue();
        (await signIn.BeginTryAsync("a", id.Id, Start)).Should().Be("better");
        (await signIn.BeginTryAsync("b", id.Id, Start)).Should().BeNull("that is another tenant");
    }

    [Fact]
    public async Task ASession_KnowsWhoItIs_AndWhomTheyStandInFor_UntilTheyLeave()
    {
        var database = await this.OpenAsync();
        var (signIn, people) = (new SignInStore(database), new PeopleStore(database, "a"));
        await people.SaveAsync(new KnownPerson(new Seat(Tom, []), "Tom", null), Start);
        await people.SaveAsync(new KnownPerson(new Seat(Anna, [Finance]), "Anna", null), Start);
        await people.SetAbsenceAsync(Anna, new Absence(Tom, Start.AddHours(1), Start.AddHours(2)), Start, "test");
        (await signIn.StartAsync("a", Priya, "password", true, Start, TimeSpan.FromHours(9))).Should().BeNull("nobody knows her");
        var secret = (await signIn.StartAsync("a", Tom, "password", true, Start, TimeSpan.FromHours(9)))!;

        (await signIn.FindAsync(secret, Start))!.StandsInFor.Should().BeEmpty();
        var found = (await signIn.FindAsync(secret, Start.AddHours(1)))!;
        (found.Tenant, found.Person.Name, found.Way, found.Verified).Should().Be(("a", "Tom", "password", true));
        found.StandsInFor.Should().ContainSingle().Which.Should().Match<Seat>(s => s.Person == Anna && s.Groups.Single() == Finance);
        (await signIn.FindAsync(secret, Start.AddHours(2)))!.StandsInFor.Should().BeEmpty();
        (await people.DeputiesAsync([Anna, Priya], Start.AddHours(1))).Should().ContainSingle().Which.For.Should().Be(Anna);
        (await signIn.FindAsync(secret, Start.AddHours(9))).Should().BeNull();
        (await signIn.FindAsync(secret + "x", Start)).Should().BeNull();
        (await people.ListAsync(9, "TO")).Should().ContainSingle();

        // Leaving at the same moment as signing in: either way nobody is left inside.
        for (var i = 0; i < 20; i++)
        {
            var entering = Task.Run(() => signIn.StartAsync("a", Tom, "password", true, Start, TimeSpan.FromHours(9)));
            await Task.WhenAll(entering, Task.Run(() => people.SwitchAsync(Tom, true, Start, "test")));
            await people.SwitchAsync(Tom, false, Start, "test");
            if (await entering is { } late)
            {
                (await signIn.FindAsync(late, Start)).Should().BeNull();
            }
        }
    }

    [Fact]
    public async Task WhatIsPostponed_IsDueLater_ButNotOnceItHasEnded()
    {
        var database = await this.OpenAsync();
        var (store, work) = (new TaskStore(database, "a"), new PendingWork(database));
        var (open, ended) = (New(Rules(Ask(1, Anna))), New(Rules(Ask(1, Anna))));
        await store.CreateAsync(open, Start);
        await store.CreateAsync(ended, Start);
        var late = Start + TimeSpan.FromDays(2);
        var due = await work.TakeDueAsync(10, TimeSpan.FromMinutes(1), late);
        await store.ChangeAsync(ended.Id, t => TaskDecisions.Answer(t, As(Anna), "approve", null, late), late);
        foreach (var task in due)
        {
            await work.PostponeAsync(task, late + TimeSpan.FromHours(1), default);
        }

        (await work.TakeDueAsync(10, TimeSpan.FromMinutes(1), late + TimeSpan.FromMinutes(59))).Should().BeEmpty();
        (await work.TakeDueAsync(10, TimeSpan.FromMinutes(1), late + TimeSpan.FromHours(1))).Should().ContainSingle().Which.Id.Should().Be(open.Id);
    }

    [Fact]
    public async Task People_AreFoundByNameAndByGroup_AndCanBeErased()
    {
        var database = await this.OpenAsync();
        var (people, others) = (new PeopleStore(database, "a"), new PeopleStore(database, "b"));
        KnownPerson Known(PersonRef who, params GroupRef[] groups) => new(new Seat(who, groups), who.Id, $"{who.Id}@example.com");
        await people.SaveAsync(Known(Anna, Finance, Finance), Start);
        await people.SaveAsync(Known(Tom), Start);
        await people.SaveAsync(Known(new PersonRef("ad", Anna.Id), new GroupRef("local", "finance")), Start);
        await others.SaveAsync(Known(Tom, Finance), Start);

        async Task<IEnumerable<PersonRef>> Of(Audience who) => (await people.OfAsync(who, 100)).Select(p => p.Seat.Person);
        (await Of(new Audience([Tom], [Finance]))).Should().BeEquivalentTo([Tom, Anna], "the same id or group from elsewhere is somebody else");
        (await Of(new Audience([Anna, Tom], []))).Should().BeEquivalentTo([Anna, Tom]);
        (await Of(new Audience([Anna], [Finance]))).Should().Equal(Anna);
        (await people.OfAsync(new Audience([], [Finance]), 100)).Single().Seat.Groups.Should().Equal(Finance);

        await people.SaveAsync(Known(Anna) with { Name = "Anna B.", Email = null }, Start);
        (await Of(new Audience([], [Finance]))).Should().BeEmpty("she left the group");
        (await people.OfAsync(Audience.Of(Anna), 1)).Should().ContainSingle().Which.Should().Match<KnownPerson>(p => p.Name == "Anna B." && p.Email == null);

        (await people.EraseAsync(Tom, Start)).Should().BeTrue();
        (await people.EraseAsync(Tom, Start)).Should().BeFalse();
        (await people.SaveAsync(Known(Tom), Start)).Should().BeFalse("whoever got this id would get the history too");
        (await Of(Audience.Of(Tom))).Should().BeEmpty();
        (await others.OfAsync(Audience.Of(Tom), 1)).Should().ContainSingle("that is another tenant's");
    }

    [Fact]
    public async Task WhatIsDue_GoesToOneTakerEach()
    {
        var database = await this.OpenAsync();
        var (store, work) = (new TaskStore(database, "a"), new PendingWork(database));
        for (var i = 0; i < 20; i++)
        {
            await store.CreateAsync(New(Rules(Ask(1, Anna))), Start);
        }

        (await work.TakeDueAsync(50, TimeSpan.FromMinutes(1), Start)).Should().BeEmpty();
        var late = Start + TimeSpan.FromDays(2);
        var taken = (await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => work.TakeDueAsync(5, TimeSpan.FromMinutes(1), late))))).SelectMany(t => t).ToList();
        taken.Select(t => t.Id).Should().HaveCountLessThanOrEqualTo(20).And.OnlyHaveUniqueItems().And.HaveCountGreaterThan(4);

        foreach (var due in taken)
        {
            await store.ChangeAsync(due.Id, t => TaskDecisions.Tick(t, late), late);
        }

        (await work.TakeDueAsync(50, TimeSpan.FromMinutes(1), late + TimeSpan.FromMinutes(2))).Should().HaveCount(20 - taken.Count, "the others are due again tomorrow");
    }

    // Whenever the server dies, a change happened or it didn't. It is made to fail at its first command, at its second, and so on.
    [Fact]
    public async Task AFailureAtAnyMoment_LeavesNothingHalfDone()
    {
        var database = await this.OpenAsync();
        var store = new TaskStore(database, "a");
        var rules = Rules(Ask(1, Anna)) with { SameSubject = new SameSubject(SubjectRule.InOrder) };
        var (first, second) = (New(rules) with { Subject = "s", AnswerTo = "x" }, New(rules) with { Subject = "s", AnswerTo = "x" });
        await store.CreateAsync(first, Start);
        var newest = Rules(Ask(1, Anna)) with { SameSubject = new SameSubject(SubjectRule.NewestOnly) };
        await store.CreateAsync(New(newest) with { Subject = "n", AnswerTo = "x" }, Start);
        var third = New(newest) with { Subject = "n" };

        var tried = 0;
        foreach (var what in new Func<TaskStore, Task>[]
        {
            s => s.CreateAsync(second, Start),
            s => s.CreateAsync(third, Start),
            s => s.ChangeAsync(first.Id, t => TaskDecisions.Answer(t, As(Anna), "approve", null, Start), Start),
        })
        {
            var before = await Everything(database);
            for (var at = 1; ; at++, tried++)
            {
                var watcher = new Watcher { FailAt = at };
                try
                {
                    await what(new TaskStore(database.Watched(watcher), "a"));
                    break;
                }
                catch (InvalidOperationException e) when (e.Message == Watcher.Failure)
                {
                    (await Everything(database)).Should().Equal(before, $"it failed at command {at}");
                }
            }

            (await Everything(database)).Should().NotEqual(before);
        }

        tried.Should().BeGreaterThan(20);
        (await store.ReadAsync(second.Id))!.Task.Status.Should().Be(TaskStatus.Open, "the first is decided, so it is its turn");
    }

    // Every command is a trip to the database, and the network makes each one slow. More are fine for a good reason, but not by accident.
    [Fact]
    public async Task EachThing_TakesFewTrips()
    {
        var watcher = new Watcher();
        var database = (await this.OpenAsync()).Watched(watcher);
        var (store, work) = (new TaskStore(database, "a"), new PendingWork(database));
        var people = Enumerable.Range(0, 30).Select(i => new PersonRef("local", $"p{i}")).ToArray();
        var task = New(Rules(new Asked(Audience.Of(people), 2, TimeSpan.FromDays(1)))) with { AnswerTo = "x" };
        async Task<int> Trips(Func<Task> what)
        {
            watcher.Count = 0;
            await what();
            return watcher.Count;
        }

        (await Trips(() => store.CreateAsync(task, Start))).Should().BeLessThanOrEqualTo(6, "create, with 30 people");
        (await Trips(() => store.ChangeAsync(task.Id, t => TaskDecisions.Answer(t, As(people[0]), "approve", null, Start), Start))).Should().BeLessThanOrEqualTo(6, "answer");
        (await Trips(() => store.InboxAsync(As(people[1], people[2], people[3])))).Should().Be(1, "inbox");
        (await Trips(() => store.ReadAsync(task.Id))).Should().Be(2, "read");
        (await Trips(() => work.TakeMessagesAsync(TaskMessages.Mail, 100, TimeSpan.FromMinutes(1), Start))).Should().Be(2, "take");
        (await Trips(() => work.TakeDueAsync(100, TimeSpan.FromMinutes(1), Start))).Should().Be(1, "nothing is due");
    }

    // Finished tasks pile up for years. The inbox must not read them.
    [Fact]
    public async Task TheInbox_ReadsOnlyWhatSomebodyIsAsked()
    {
        var watcher = new Watcher();
        var database = await this.OpenAsync();
        await database.WriteAsync(
            async db =>
            {
                var rows = Enumerable.Range(0, 20_000).Select(i => new TaskRow { Id = $"{i:x32}", Tenant = "a", Type = "t", Status = i % 10 == 0 ? 1 : 2, DueAt = i, AskerProvider = "local", AskerId = "x" }).ToList();
                await db.Tasks.BulkCopyAsync(new BulkCopyOptions { BulkCopyType = BulkCopyType.MultipleRows }, rows);
                await db.People.BulkCopyAsync(rows.Where(r => r.Status == 1).Select((r, i) => new TaskPersonRow { Task = r.Id, Provider = "local", Id = i % 40 == 0 ? "anna" : $"p{i % 40}" }));
                return await db.ExecuteAsync("ANALYZE");
            },
            default);

        (await new TaskStore(database.Watched(watcher), "a").InboxAsync(new Actor(new Seat(Anna, [Approvers, Finance]), [new Seat(Tom, [new("local", "finance")])]), 10)).Lines.Should().HaveCount(10);

        var plan = await database.ReadAsync(db => this.PlanAsync(db, watcher.Last));
        plan.Should().NotMatchRegex("(?m)SCAN t(_[0-9]+)?$|AUTOMATIC|Seq Scan on tasks", $"it reads all tasks:\n{plan}");
    }

    /// <summary>Asks how the database runs a statement.</summary>
    /// <param name="db">The database.</param>
    /// <param name="command">The statement.</param>
    /// <returns>Its plan, a line for each step.</returns>
    private protected abstract Task<string> PlanAsync(Db db, (string Sql, IReadOnlyList<DbParameter> Parameters) command);

    /// <summary>Opens an empty database with tables.</summary>
    /// <returns>The database.</returns>
    protected abstract Task<ProcessesDatabase> OpenAsync();

    private static NewTask New(TaskRules rules, string? key = null, DateTimeOffset? at = null)
        => new(Guid.CreateVersion7(at ?? DateTimeOffset.UtcNow), "dotflow", key ?? $"k{Interlocked.Increment(ref keys)}", "import-approval", 1, rules, "{\"rows\":4212}", "sha256:x", "Load 4,212 rows", "4,212 rows would change.");

    private static Task<List<string>> Everything(ProcessesDatabase database) => database.ReadAsync(async db =>
    {
        var all = new List<string>();
        all.AddRange((await db.Events.ToListAsync()).Select(e => $"{e.Task} {e.Version} {e.Json}"));
        all.AddRange((await db.Tasks.ToListAsync()).Select(t => $"{t.Id} {t.Status} {t.Version} {t.NextAt}"));
        all.AddRange((await db.People.ToListAsync()).Select(p => $"{p.Task} {p.Role} {p.Id}"));
        all.AddRange((await db.Content.ToListAsync()).Select(c => c.Task));
        all.AddRange((await db.Keys.ToListAsync()).Select(k => k.Key));
        all.AddRange((await db.Subjects.ToListAsync()).Select(s => s.Subject));
        all.AddRange((await db.Outbox.ToListAsync()).Select(o => o.Task + o.Json));
        all.Sort(StringComparer.Ordinal);
        return all;
    });

    /// <summary>Counts commands, and can make one fail.</summary>
    private sealed class Watcher : CommandInterceptor
    {
        public const string Failure = "The server died.";

        public int Count { get; set; }

        public int FailAt { get; set; }

        public (string Sql, IReadOnlyList<DbParameter> Parameters) Last { get; private set; }

        public override DbCommand CommandInitialized(CommandEventData eventData, DbCommand command)
        {
            this.Last = (command.CommandText, [.. command.Parameters.Cast<DbParameter>()]);
            return ++this.Count == this.FailAt ? throw new InvalidOperationException(Failure) : command;
        }
    }
}
