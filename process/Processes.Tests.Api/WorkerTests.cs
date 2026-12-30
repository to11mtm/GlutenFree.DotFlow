// <copyright file="WorkerTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests.Api;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Processes.Api.Work;
using Processes.Core;
using Processes.Store;
using Processes.Types;
using static Processes.Tests.Api.Talk;

/// <summary>Answers, mails and reminders: that they arrive, once if possible and never not at all, and to the right people.</summary>
public sealed class WorkerTests : IAsyncLifetime
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("processes-");
    private readonly MailBox box = new();
    private Caller caller = null!;
    private TestServer server = null!;

    /// <inheritdoc/>
    public async Task InitializeAsync()
    {
        this.caller = await Caller.StartAsync();
        this.server = this.Start();
    }

    /// <inheritdoc/>
    public async Task DisposeAsync()
    {
        await this.server.DisposeAsync();
        await this.caller.DisposeAsync();
        this.box.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        this.folder.Delete(recursive: true);
    }

    [Fact]
    public async Task TheAnswer_GoesToWhoeverAsked_WithWhoAndWhy()
    {
        var id = await this.DecidedAsync("Looks right");

        (await this.Send()).Should().Be(1);
        (await this.Send()).Should().Be(0);

        var (path, _, body) = this.caller.Got.Should().ContainSingle().Subject;
        path.Should().Be("/signal/abc");
        (body.Text("taskId"), body.Text("outcome"), body.GetProperty("agreed").GetBoolean(), body.Text("comment")).Should().Be((id, "approve", true, "Looks right"));
        body.Each("by", "person").Should().Equal("local:anna");
        body.Text("content").Should().StartWith("sha256:");
        (await this.HistoryAsync(id)).Should().EndWith(["decided", "caller-told"]);
    }

    [Fact]
    public async Task WhenTheCallerIsDown_ItIsTriedAgain_WithLongerPauses_AndTheSameId()
    {
        this.caller.Status = 503;
        var id = await this.DecidedAsync();
        foreach (var pause in new[] { 5, 10, 20, 40 })
        {
            (await this.Send()).Should().Be(1);
            this.server.Time.Now += TimeSpan.FromSeconds(pause - 1);
            (await this.Send()).Should().Be(0, "it waits {0} seconds", pause);
            this.server.Time.Now += TimeSpan.FromSeconds(1);
        }

        this.caller.Status = 200;
        (await this.Send()).Should().Be(1);
        this.caller.Got.Should().HaveCount(5);
        this.caller.Got.Select(g => g.Id).Distinct().Should().ContainSingle("the caller can see that it is the same");
        (await this.HistoryAsync(id)).Last().Should().Be("caller-told");
    }

    [Fact]
    public void ThePauses_Grow_AndEndAfterSevenDays()
    {
        var since = DateTimeOffset.UnixEpoch;
        Enumerable.Range(1, 12).Select(i => (Retry.After(i, since, since)!.Value - since).TotalSeconds).Should().Equal(5, 10, 20, 40, 80, 160, 320, 640, 1280, 2560, 3600, 3600);
        Retry.After(1000, since, since + TimeSpan.FromDays(6.9)).Should().NotBeNull();
        Retry.After(1000, since, since + TimeSpan.FromDays(7)).Should().BeNull();
    }

    [Theory]
    [InlineData(410, "nobodyWaits", 0)]
    [InlineData(404, "givenUp", 1)]
    [InlineData(400, "givenUp", 1)]
    [InlineData(302, "givenUp", 1)]
    public async Task WhatWontGetBetter_IsNotTriedAgain(int status, string result, int givenUp)
    {
        this.caller.Status = status;
        var id = await this.DecidedAsync();
        await this.Send();
        this.server.Time.Now += TimeSpan.FromDays(1);
        (await this.Send()).Should().Be(0);

        this.caller.Got.Should().ContainSingle("a redirect isn't followed either");
        var stored = (await new TaskStore(this.server.Database, "default").ReadAsync(Guid.Parse(id)))!;
        stored.Task.Told.Should().Be(Enum.Parse<TellResult>(result, ignoreCase: true));
        (await new PendingWork(this.server.Database).GivenUpAsync("default", 10)).Should().HaveCount(givenUp, "an administrator can see it");
    }

    // The worst moment: the caller has the answer, and this server dies before it can note it.
    [Fact]
    public async Task WhenTheServerDiesAfterSending_ItIsSentAgain_AndNotedOnce()
    {
        var id = await this.DecidedAsync();
        using var death = new CancellationTokenSource();
        this.caller.Before = death.Cancel;
        await FluentActions.Awaiting(() => this.server.Services.GetRequiredService<AnswerWorker>().RunOnceAsync(death.Token)).Should().ThrowAsync<OperationCanceledException>();
        this.caller.Before = null;
        (await this.HistoryAsync(id)).Should().NotContain("caller-told");

        await using var another = this.Start();
        another.Time.Now = this.server.Time.Now + TimeSpan.FromSeconds(59);
        (await another.Services.GetRequiredService<AnswerWorker>().RunOnceAsync(default)).Should().Be(0, "the first one could still be at it");
        another.Time.Now += TimeSpan.FromSeconds(2);
        (await another.Services.GetRequiredService<AnswerWorker>().RunOnceAsync(default)).Should().Be(1);

        this.caller.Got.Should().HaveCount(2);
        this.caller.Got.Select(g => g.Id).Distinct().Should().ContainSingle();
        (await this.HistoryAsync(id)).Count(w => w == "caller-told").Should().Be(1);
    }

    [Fact]
    public async Task AnAddress_ThatIsntAllowedAnyMore_GetsNothing()
    {
        var id = await this.DecidedAsync();
        await using var stricter = this.Start(("Answers:Allowed:0", "https://dotflow.example/"));
        await stricter.Services.GetRequiredService<AnswerWorker>().RunOnceAsync(default);
        this.caller.Got.Should().BeEmpty();
        (await this.HistoryAsync(id)).Last().Should().Be("caller-told");
    }

    [Fact]
    public async Task ReplacedAndWithdrawn_AreToldToo()
    {
        var dotflow = await this.server.SystemAsync();
        await dotflow.AskAsync(Import("a", subject: "s", answerTo: this.caller.Url + "signal/a"));
        var second = await dotflow.AskAsync(Import("b", rows: 1, subject: "s", answerTo: this.caller.Url + "signal/b"));
        await dotflow.Post($"/api/v1/tasks/{second}/withdraw", new { text = "cancelled" });
        await this.Send();
        this.caller.Got.OrderBy(g => g.Path).Select(g => (g.Path, g.Body.Text("outcome"), g.Body.GetProperty("agreed").GetBoolean())).Should().Equal(("/signal/a", "replaced", false), ("/signal/b", "withdrawn", false));
    }

    [Fact]
    public async Task AMail_GoesToEachWhoCanDecide_AndNobodyElse()
    {
        await this.KnowAsync("anna", Owners);
        await this.KnowAsync("tom", Owners);
        await this.KnowAsync("sam", Owners);
        await this.KnowAsync("priya", "local:cooks");
        await this.KnowAsync("nomail", Owners, email: null);
        var id = await (await this.server.SystemAsync()).AskAsync(Import("k", askedBy: "local:sam"));

        await this.Mail();

        this.box.To.Should().BeEquivalentTo("anna@example.com", "tom@example.com");
        var mail = this.box.Got.First(m => m.To.ToString().Contains("anna", StringComparison.Ordinal));
        mail.Subject.Should().Be("Load 4,212 changed rows");
        mail.TextBody.Should().Contain("Your decision is needed").And.Contain($"https://approvals.example/tasks/{id}").And.Contain("changed: 3,995").And.NotContain("tom");
        mail.Headers["Auto-Submitted"].Should().Be("auto-generated");
        (await this.Mail()).Should().Be(0);
    }

    [Fact]
    public async Task LaterMails_GoToThoseItConcerns()
    {
        await this.KnowAsync("anna", Owners);
        await this.KnowAsync("tom", Owners);
        await this.KnowAsync("priya");
        await this.KnowAsync("lukas", "local:data-owner-deputies");
        var id = await (await this.server.SystemAsync()).AskAsync(Import("k"));
        await this.Mail();
        this.box.Got.Clear();

        await this.server.Person("local:anna", Owners).Post($"/api/v1/me/tasks/{id}/hand-over", new { to = "local:priya" });
        await this.Mail();
        this.box.To.Should().Equal("priya@example.com");
        this.box.Got.Single().TextBody.Should().Contain("handed this to you");
        this.box.Got.Clear();

        this.server.Time.Now += TimeSpan.FromDays(2);
        await this.server.Services.GetRequiredService<DueWorker>().RunOnceAsync(default);
        await this.Mail();
        this.box.To.Should().BeEquivalentTo("tom@example.com", "priya@example.com", "lukas@example.com");
        this.box.Got.Should().OnlyContain(m => m.Subject!.StartsWith("Reminder: "));
    }

    [Fact]
    public async Task ADeputy_GetsTheMailToo_WhileSomebodyIsAway()
    {
        await this.KnowAsync("anna", Owners);
        await this.KnowAsync("tom");
        await this.KnowAsync("priya");
        var people = new PeopleStore(this.server.Database, "default");
        var now = this.server.Time.Now;
        await people.SetAbsenceAsync(new PersonRef("local", "anna"), new Absence(new PersonRef("local", "tom"), now, now.AddDays(1)), now, "test");
        await (await this.server.SystemAsync()).AskAsync(Import("k"));
        await (await this.server.SystemAsync()).AskAsync(Import("k2", askedBy: "local:tom"));
        await this.Mail();
        this.box.To.Should().BeEquivalentTo("anna@example.com", "tom@example.com", "anna@example.com");
    }

    [Fact]
    public async Task ADecidedTask_SendsNoOldMails()
    {
        await this.KnowAsync("anna", Owners);
        var id = await (await this.server.SystemAsync()).AskAsync(Import("k"));
        await this.server.Services.GetRequiredService<MailSplitter>().RunOnceAsync(default);
        await this.server.Person("local:anna", Owners).AnswerAsync(id, "approve");
        await this.Mail();
        this.box.Got.Should().BeEmpty();
    }

    [Fact]
    public async Task WhoeverAnsweredWhileMailsCouldntBeSent_GetsNoneAnyMore()
    {
        await this.KnowAsync("priya", Approvers);
        await this.KnowAsync("tom", Approvers);
        this.box.Down = true;
        var id = await (await this.server.SystemAsync()).AskAsync(Release("k"));
        await this.Mail();
        (await this.server.Person("local:priya", Approvers).AnswerAsync(id, "approve")).Status.Should().Be(200);
        this.box.Down = false;
        this.server.Time.Now += TimeSpan.FromMinutes(1);
        await this.Mail();
        this.box.To.Should().Equal(["tom@example.com"], "it takes two, and she has done her part");
    }

    [Fact]
    public async Task OneBadAddress_HoldsNobodyUp_AndAMailServerThatIsDownIsTriedAgain()
    {
        await this.KnowAsync("anna", Owners);
        await this.KnowAsync("bad", Owners);
        await this.KnowAsync("tom", Owners);
        this.box.Refuse["bad@example.com"] = "550 no such user";
        this.box.Down = true;
        await (await this.server.SystemAsync()).AskAsync(Import("k"));
        await this.Mail();
        this.box.Got.Should().BeEmpty();

        this.box.Down = false;
        this.server.Time.Now += TimeSpan.FromMinutes(1);
        await this.Mail();
        this.box.To.Should().BeEquivalentTo("anna@example.com", "tom@example.com");
        this.server.Time.Now += TimeSpan.FromHours(2);
        await this.Mail();
        this.box.Got.Should().HaveCount(2, "nobody gets it twice");
        (await new PendingWork(this.server.Database).GivenUpAsync("default", 10)).Should().ContainSingle().Which.Error.Should().Contain("550");
    }

    [Fact]
    public async Task ATitle_CantAddHeadersToAMail()
    {
        await this.KnowAsync("anna", Owners, name: "Anna\r\nBcc: evil@example.com");
        var ci = await this.server.SystemAsync("ci", mayPublish: true);
        await ci.Put("/api/v1/types/note", new { definition = new { name = "note", title = "Note", who = new { groups = new[] { Owners } }, within = "1d", answers = new[] { new { key = "ok", text = "OK", agrees = true } } }, page = "input a text\ntitle {{a}}\ntext {{a}}" });
        await ci.AskAsync(new { type = "note", key = "k", values = new { a = "Hello\r\nBcc: evil@example.com\r\n\r\nbody" } });
        await this.Mail();
        var mail = this.box.Got.Should().ContainSingle().Subject;
        mail.Bcc.Count.Should().Be(0);
        mail.Headers.Select(h => h.Field).Should().NotContain("Bcc");
        mail.Subject.Should().Be("Hello Bcc: evil@example.com body");
    }

    [Fact]
    public async Task WithoutAMailServer_NothingPilesUp()
    {
        await this.KnowAsync("anna", Owners);
        await using var without = this.Start(("Mail:Host", string.Empty));
        await (await without.SystemAsync()).AskAsync(Import("k"));
        (await without.Services.GetRequiredService<MailSplitter>().RunOnceAsync(default)).Should().Be(1);
        this.server.Time.Now += TimeSpan.FromMinutes(5);
        await this.Mail();
        this.box.Got.Should().BeEmpty("a mail server that is set up later must not send old news");
    }

    [Fact]
    public async Task WhoDecides_IsLookedUpAgainOnTime_AndOneBrokenTaskHoldsNobodyUp()
    {
        var ci = await this.server.SystemAsync("ci", mayPublish: true);
        object Type(string name, object who) => new { definition = new { name, title = "T", who, within = "9d", refreshEvery = "1d", answers = new[] { new { key = "ok", text = "OK", agrees = true } } }, page = "text x" };
        await ci.Put("/api/v1/types/one", Type("one", new { people = new[] { "local:anna" } }));
        await ci.Put("/api/v1/types/two", Type("two", new { people = new[] { "local:anna" } }));
        var broken = await ci.AskAsync(new { type = "one", key = "a", values = new { } });
        var fine = await ci.AskAsync(new { type = "two", key = "b", values = new { } });
        await ci.Put("/api/v1/types/one", Type("one", new { fromValue = "boss" }));
        await ci.Put("/api/v1/types/two", Type("two", new { people = new[] { "local:tom" } }));

        this.server.Time.Now += TimeSpan.FromDays(1);
        var due = this.server.Services.GetRequiredService<DueWorker>();
        (await due.RunOnceAsync(default)).Should().Be(2);
        (await due.RunOnceAsync(default)).Should().Be(0, "neither is due again at once");

        (await this.server.Person("local:tom").Get("/api/v1/me/inbox")).Body.Each("tasks", "id").Should().Equal(fine);
        (await this.server.Person("local:anna").Get("/api/v1/me/inbox")).Body.Each("tasks", "id").Should().Equal(broken);
        this.server.Time.Now += TimeSpan.FromHours(1);
        (await due.RunOnceAsync(default)).Should().Be(1, "the broken one is tried again, the other one tomorrow");
        this.server.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task WhoLeftTheGroup_DoesntCountAnyMore_ButSomebodyUnknownStillDoes()
    {
        var ci = await this.server.SystemAsync("ci", mayPublish: true);
        await ci.Put("/api/v1/types/three", new { definition = new { name = "three", title = "T", who = new { groups = new[] { Owners } }, need = 3, within = "9d", refreshEvery = "1d", recheckAnswers = true, answers = new[] { new { key = "ok", text = "OK", agrees = true } } }, page = "text x" });
        var id = await ci.AskAsync(new { type = "three", key = "a", values = new { } });
        await this.KnowAsync("anna", Owners);
        await this.server.Person("local:anna", Owners).AnswerAsync(id, "ok");
        await this.server.Person("local:tom", Owners).AnswerAsync(id, "ok");
        await this.KnowAsync("anna", "local:cooks");

        this.server.Time.Now += TimeSpan.FromDays(1);
        await this.server.Services.GetRequiredService<DueWorker>().RunOnceAsync(default);

        var task = (await new TaskStore(this.server.Database, "default").ReadAsync(Guid.Parse(id)))!.Task;
        task.Counting.Select(a => a.For.Id).Should().Equal("tom");
    }

    [Fact]
    public async Task TheRealLoops_DoItByThemselves_AndSoon()
    {
        await this.KnowAsync("anna", Owners);
        await using var working = this.Start(("Work:Enabled", "true"), ("Work:EverySeconds", "30"));
        var id = await (await working.SystemAsync()).AskAsync(Import("k", answerTo: this.caller.Url + "signal/abc"));
        await Until(() => !this.box.Got.IsEmpty);
        await working.Person("local:anna", Owners).AnswerAsync(id, "approve");
        await Until(() => !this.caller.Got.IsEmpty);

        // The same on a page, which answers by sending the browser on.
        this.caller.Got.Clear();
        var next = await (await working.SystemAsync()).AskAsync(Import("k2", answerTo: this.caller.Url + "signal/def"));
        var browser = working.Person("local:anna", Owners);
        browser.BaseAddress = new Uri("https://localhost"); // PublicUrl is one, so cookies are only sent encrypted
        var html = await (await browser.GetAsync($"/tasks/{next}")).Content.ReadAsStringAsync();
        string Field(string name) => System.Text.RegularExpressions.Regex.Match(html, $"name=\"{name}\" value=\"([^\"]+)\"").Groups[1].Value;
        using var form = new FormUrlEncodedContent([new("_handler", "answer"), new("__RequestVerificationToken", Field("__RequestVerificationToken")), new("Content", Field("Content")), new("Outcome", "approve")]);
        using var sent = await browser.PostAsync($"/tasks/{next}", form);
        sent.IsSuccessStatusCode.Should().BeTrue(string.Join('\n', working.Errors) + await sent.Content.ReadAsStringAsync());
        await Until(() => !this.caller.Got.IsEmpty);

        static async Task Until(Func<bool> done)
        {
            for (var i = 0; i < 200 && !done(); i++)
            {
                await Task.Delay(50);
            }

            done().Should().BeTrue("a change wakes the workers, long before they would look again");
        }
    }

    private TestServer Start(params (string Name, string Value)[] more) => new(
    [
        ("Database:Kind", "sqlite"), ("Database:File", Path.Combine(this.folder.FullName, "p.db")), ("Answers:Allowed:0", this.caller.Url + "signal/"),
        ("PublicUrl", "https://approvals.example/"), ("Mail:Host", "127.0.0.1"), ("Mail:Port", $"{this.box.Port}"), ("Mail:Security", "none"), ("Mail:From", "Approvals <approvals@example.com>"),
        .. more,
    ]);

    private Task<int> Send() => this.server.Services.GetRequiredService<AnswerWorker>().RunOnceAsync(default);

    private async Task<int> Mail() => await this.server.Services.GetRequiredService<MailSplitter>().RunOnceAsync(default) + await this.server.Services.GetRequiredService<MailWorker>().RunOnceAsync(default);

    private async Task<string> DecidedAsync(string? comment = null)
    {
        var id = await (await this.server.SystemAsync()).AskAsync(Import("k", answerTo: this.caller.Url + "signal/abc"));
        (await this.server.Person("local:anna", Owners).AnswerAsync(id, "approve", comment)).Status.Should().Be(200);
        return id;
    }

    private async Task<List<string>> HistoryAsync(string id) => [.. (await new TaskStore(this.server.Database, "default").ReadAsync(Guid.Parse(id)))!.Events.Select(e => TaskEventJson.Write(e).Name)];

    private Task KnowAsync(string id, string? group = null, string? email = "", string? name = null)
        => new PeopleStore(this.server.Database, "default").SaveAsync(
            new KnownPerson(new Seat(new PersonRef("local", id), Names.TryGroup(group, out var g) ? [g] : []), name ?? id, email?.Length == 0 ? $"{id}@example.com" : email),
            this.server.Time.Now);
}
