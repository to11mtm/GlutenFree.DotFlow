// <copyright file="PageTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests.Api;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Processes.Api.Pages;
using Processes.Api.SignIn;
using Processes.Core;
using Processes.Store;
using Processes.Types;
using static Processes.Tests.Api.Talk;

/// <summary>The pages, used as a browser without scripts uses them: follow links, fill in forms, press buttons.</summary>
public sealed class PageTests : IAsyncLifetime
{
    private const string Good = "seven green garden chairs";
    private const string Evil = "<script>alert(1)</script>\"'><img src=x onerror=alert(1)>";

    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("processes-");
    private TestServer server = null!;

    /// <inheritdoc/>
    public Task InitializeAsync()
    {
        this.server = new TestServer(("Database:Kind", "sqlite"), ("Database:File", Path.Combine(this.folder.FullName, "p.db")));
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async Task DisposeAsync()
    {
        await this.server.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        this.folder.Delete(recursive: true);
    }

    [Fact]
    public async Task FromTheFirstStart_ToTheFirstDecision_WithNothingButPages()
    {
        var admin = this.Browser();
        var token = System.Text.RegularExpressions.Regex.Match(this.server.Warnings.First(w => w.Contains("no administrator", StringComparison.Ordinal)), "welcome#(.+)$").Groups[1].Value;
        await admin.GoAsync("/welcome");
        await admin.SendAsync(new() { ["Token"] = "http://localhost/welcome#" + token });
        await admin.SendAsync(new() { ["Account"] = "root", ["FullName"] = "Ruth Root", ["Password"] = Good, ["Again"] = Good + "x" });
        admin.Alert.Should().Contain("aren't the same");
        await admin.SendAsync(new() { ["Password"] = Good, ["Again"] = Good });
        admin.Title.Should().Be("Nothing waits for you");

        await admin.ClickAsync("Administration");
        await admin.ClickAsync("People");
        await admin.ClickAsync("New person");
        await admin.SendAsync(new() { ["NewId"] = "local:anna", ["Name"] = "Anna Berg", ["Email"] = "anna@example.com", ["Groups"] = Owners }, "Save");
        await admin.SendAsync([], "Make a link to choose a password");
        var link = admin.Page.QuerySelector("pre")!.TextContent;

        var id = await (await this.server.SystemAsync()).AskAsync(Import("k", askedBy: "local:root"));
        var anna = this.Browser();
        await anna.GoAsync("/welcome");
        await anna.SendAsync(new() { ["Token"] = link });
        await anna.SendAsync(new() { ["Password"] = Good, ["Again"] = Good });
        anna.Title.Should().Be("1 task waits for you");
        await anna.ClickAsync("Load 4,212 changed rows");
        anna.Text.Should().Contain("Ruth Root asked").And.Contain("3,995").And.Contain("This is more than last time");

        await anna.SendAsync([], "Refuse the file");
        anna.Alert.Should().NotBeEmpty("a reason is needed");
        await anna.SendAsync(new() { ["Comment"] = "Prices look fine" }, "Load 4,212 rows");
        anna.Text.Should().Contain("Your answer is saved").And.Contain("Nothing waits for you");
        await anna.ClickAsync("You answered");
        await anna.ClickAsync("Load 4,212 changed rows");
        anna.Text.Should().Contain("Decided: Load 4,212 rows").And.Contain("Anna Berg: Load 4,212 rows").And.Contain("Prices look fine");
        anna.Page.QuerySelectorAll("button[name=Outcome]").Should().BeEmpty();
        (await new TaskStore(this.server.Database, "default").ReadAsync(Guid.Parse(id)))!.Task.Outcome.Should().Be("approve");
        await anna.SendAsync([], "Sign out");
        anna.Title.Should().Be("Sign in");
        await anna.GoAsync("/");
        anna.Title.Should().Be("Sign in");
    }

    [Fact]
    public async Task WhoeverFollowsALink_SignsIn_AndComesToWhereTheyWanted()
    {
        await this.AccountAsync("anna", Owners);
        await this.AccountAsync("eve");
        var id = await (await this.server.SystemAsync()).AskAsync(Import("k"));
        var anna = this.Browser();
        await anna.GoAsync($"/tasks/{id}");
        anna.Title.Should().Be("Sign in");
        await anna.SendAsync(new() { ["Name"] = "anna", ["Password"] = "wrong wrong wrong" });
        anna.Alert.Should().Contain("don't belong together");
        await anna.SendAsync(new() { ["Name"] = "anna", ["Password"] = Good });
        anna.Title.Should().Be("Load 4,212 changed rows");

        var eve = await this.SignedInAsync("eve");
        await eve.GoAsync($"/tasks/{id}", 404);
        eve.Text.Should().NotContain("4,212").And.Contain("There is no such task");
        await eve.GoAsync("/admin", 403);
        await eve.GoAsync("/nowhere", 404);
        await eve.GoAsync("/sign-in?problem=" + Uri.EscapeDataString("Call 555-1234 now"));
        eve.Text.Should().NotContain("555").And.Contain("didn't work");
        await eve.SendAsync(new() { ["Name"] = "eve", ["Password"] = Good }, at: "/sign-in?returnTo=//evil.example");
        eve.Address.Should().Be("/");
    }

    [Fact]
    public async Task WhatOthersWrote_IsTextAndNothingElse()
    {
        await this.AccountAsync("anna", Owners);
        await this.AccountAsync("tom", Owners);
        await new PeopleStore(this.server.Database, "default").SaveAsync(new KnownPerson(new Seat(new PersonRef("local", "sam"), []), Evil, null), DateTimeOffset.UtcNow);
        var ci = await this.server.SystemAsync("ci", mayPublish: true);
        await ci.Put("/api/v1/types/note", new
        {
            definition = new { name = "note", title = Evil, who = new { groups = new[] { Owners } }, within = "1d", answers = new[] { new { key = "ok", text = "{{a}}", agrees = true } } },
            page = "input a text\ninput l list\ntitle {{a}}\nsummary {{a}}\ntext {{a}}\nnote {{a}}\nfacts\n  x = {{a}}\nfigures\n  x = {{a}}\nsection {{a}}\n  table l\n    x = {{b}}\n",
        });
        var id = await ci.AskAsync(new { type = "note", key = "k", askedBy = "local:sam", values = new { a = Evil, l = new[] { new { b = Evil } } } });
        var anna = await this.SignedInAsync("anna");
        await anna.ClickAsync(Evil);
        anna.Page.QuerySelectorAll("img").Should().BeEmpty();
        anna.Page.QuerySelectorAll("script").Should().ContainSingle();
        anna.Text.Split("alert(1)").Length.Should().BeGreaterThan(12, "it is all there, as text");
        await anna.SendAsync(new() { ["Text"] = Evil }, "Save");
        anna.Page.QuerySelector("q")!.TextContent.Should().Be(Evil);
        anna.Address.Should().Be($"/tasks/{id}");
    }

    [Fact]
    public async Task AFormFromElsewhere_OrFromTooLongAgo_DoesNothing()
    {
        await this.AccountAsync("anna", Owners);
        var id = await (await this.server.SystemAsync()).AskAsync(Import("k"));
        var anna = await this.SignedInAsync("anna");
        await anna.GoAsync($"/tasks/{id}");
        var content = anna.Page.QuerySelector<IHtmlInputElement>("input[name=Content]")!.Value;

        (await anna.PostAsync($"/tasks/{id}", new() { ["_handler"] = "answer", ["Outcome"] = "approve", ["Content"] = content })).Should().Be(400, "it lacks the secret of the form");
        anna.LastText.Should().Contain("This page was open too long");
        (await anna.PostAsync("/nowhere", [])).Should().Be(404);
        (await anna.PostAsync("/sign-out", [], "https://evil.example")).Should().Be(403);
        await anna.SendAsync(new() { ["Content"] = "sha256:other" }, "Load 4,212 rows");
        anna.Alert.Should().Contain("This isn't what the task shows");
        (await new TaskStore(this.server.Database, "default").ReadAsync(Guid.Parse(id)))!.Task.HasEnded.Should().BeFalse();

        // Two of the same people are faster than this page.
        var old = anna.Page;
        await this.server.Person("local:tom", Owners).AnswerAsync(id, "approve");
        anna.Page = old;
        await anna.SendAsync([], "Load 4,212 rows");
        anna.Alert.Should().NotBeEmpty();
        anna.Text.Should().Contain("Decided: Load 4,212 rows").And.Contain("local:tom");
    }

    [Fact]
    public async Task SomebodyAway_IsStoodInFor_AndTheTaskSaysForWhom()
    {
        await this.AccountAsync("anna", Owners);
        await this.AccountAsync("tom", Owners);
        var id = await (await this.server.SystemAsync()).AskAsync(Import("k"));
        var (anna, tom) = (await this.SignedInAsync("anna"), await this.SignedInAsync("tom"));
        await anna.ClickAsync("Being away");
        await anna.SendAsync(new() { ["find"] = "tom" }, "Search");
        await anna.SendAsync(new() { ["From"] = "2027-01-15", ["Until"] = "2027-01-14" }, "tom stands in");
        anna.Alert.Should().Contain("The last day");
        await anna.SendAsync(new() { ["From"] = "2027-01-14", ["Until"] = "2027-01-15", ["Zone"] = "Europe/Berlin" }, "tom stands in");
        anna.Text.Should().Contain("tom stands in for you");
        var absence = (await new PeopleStore(this.server.Database, "default").AbsenceAsync(new PersonRef("local", "anna")))!;
        (absence.From, absence.Until).Should().Be((new DateTimeOffset(2027, 1, 13, 23, 0, 0, TimeSpan.Zero), new DateTimeOffset(2027, 1, 15, 23, 0, 0, TimeSpan.Zero)));

        await tom.GoAsync($"/tasks/{id}");
        tom.Text.Should().Contain("You stand in for anna");
        await tom.SendAsync(new() { ["For"] = "local:anna" }, "Load 4,212 rows");
        var given = (await new TaskStore(this.server.Database, "default").ReadAsync(Guid.Parse(id)))!.Task.Answers.Single();
        (given.By.Id, given.For.Id).Should().Be(("tom", "anna"));
        await anna.SendAsync([], "I'm here");
        (await new PeopleStore(this.server.Database, "default").AbsenceAsync(new PersonRef("local", "anna"))).Should().BeNull();
    }

    [Fact]
    public async Task ATask_CanBeHandedOver_AndTheWrongPeopleLookedUpAgain()
    {
        await this.AccountAsync("anna", Owners);
        await this.AccountAsync("priya");
        await this.AccountAsync("sam");
        var id = await (await this.server.SystemAsync()).AskAsync(Import("k", askedBy: "local:sam"));
        var anna = await this.SignedInAsync("anna");
        await anna.GoAsync($"/tasks/{id}");
        await anna.SendAsync(new() { ["find"] = "zz" }, "Search");
        anna.Text.Should().Contain("Nobody has this name");
        await anna.SendAsync(new() { ["find"] = "PRI" }, "Search");
        await anna.SendAsync([], "Hand it to priya");
        anna.Text.Should().Contain("Handed over");
        var priya = await this.SignedInAsync("priya");
        priya.Title.Should().Be("1 task waits for you");
        await priya.ClickAsync("Only you by name");
        await priya.ClickAsync("Load 4,212 changed rows");
        priya.Text.Should().Contain("anna handed it to priya");
        priya.Text.Should().NotContain("The wrong people are asked", "she didn't ask for it");

        var sam = await this.SignedInAsync("sam");
        await sam.ClickAsync("You asked");
        await sam.ClickAsync("Load 4,212 changed rows");
        await sam.SendAsync([], "Look up again who decides");
        sam.Text.Should().Contain("The same people decide");
    }

    [Fact]
    public async Task Administrators_SeeWhatNeedsHelp_AndLookAfterPeople()
    {
        await this.AccountAsync("root", "local:administrators");
        await this.AccountAsync("anna", Owners);
        var system = await this.server.SystemAsync();
        var id = await system.AskAsync(Import("k", answerTo: Signal));
        await this.server.Person("local:anna", Owners).AnswerAsync(id, "approve");
        var work = this.server.Services.GetRequiredService<PendingWork>();
        var message = (await work.TakeMessagesAsync(TaskMessages.Answer, 1, TimeSpan.FromMinutes(1), this.server.Time.Now)).Single();
        await work.FailedAsync(message.Id, "The caller answered 404.", null);

        var admin = await this.SignedInAsync("root");
        await admin.ClickAsync("Administration");
        admin.Text.Should().Contain("The caller answered 404.");
        await admin.SendAsync([], "Try again");
        admin.Text.Should().Contain("Nothing needs help");
        (await work.TakeMessagesAsync(TaskMessages.Answer, 1, TimeSpan.FromMinutes(1), this.server.Time.Now)).Should().ContainSingle();

        await admin.ClickAsync("People");
        await admin.ClickAsync("anna");
        await admin.SendAsync(new() { ["Groups"] = "nonsense" }, "Save");
        admin.Alert.Should().Contain("isn't a group");
        await admin.SendAsync(new() { ["Name"] = "Anna B.", ["Groups"] = "local:cooks\r\nlocal:auditors" }, "Save");
        admin.Title.Should().Be("Anna B.");
        await admin.SendAsync([], "Switch off");
        admin.Text.Should().Contain("Switch on again");
        await admin.SendAsync([], "Erase");
        admin.Address.Should().Be("/admin/people");
        admin.Text.Should().NotContain("Anna B.").And.Contain("erased: local:anna").And.NotContain("still name that person");
        await admin.GoAsync("/admin/people?named=" + id + ",nonsense");
        admin.Page.QuerySelectorAll(".note a").Should().ContainSingle();
        await admin.GoAsync("/admin/person");
        await admin.SendAsync(new() { ["NewId"] = "local:anna", ["Name"] = "Anna" }, "Save");
        admin.Alert.Should().Contain("erased");

        await admin.ClickAsync("Task types");
        await admin.ClickAsync("import-approval");
        admin.Text.Should().Contain("Example: Many rows").And.Contain("Load 4,212 changed rows").And.Contain("newest-only");
    }

    [Fact]
    public async Task APage_TellsBrowsersWhatIsntAllowed()
    {
        using var client = this.server.CreateClient();
        using var page = await client.GetAsync("/sign-in");
        var policy = page.Headers.GetValues("Content-Security-Policy").Single();
        policy.Should().Contain("default-src 'none'").And.Contain("frame-ancestors 'none'").And.NotContain("unsafe");
        using var withoutForm = await client.GetAsync("/problem/404");
        withoutForm.Headers.CacheControl!.NoStore.Should().BeTrue("the next person at this computer could look at it");
        using var look = await client.GetAsync(Site.CssPath);
        (look.Content.Headers.ContentType!.MediaType, look.Headers.CacheControl!.MaxAge).Should().Be(("text/css", TimeSpan.FromDays(365)));
        (await client.Get("/api/v1/nowhere")).Status.Should().Be(404);
    }

    [Theory]
    [InlineData("2027-01-14", "Europe/Berlin", "2027-01-13T23:00:00Z")]
    [InlineData("2027-07-14", "Europe/Berlin", "2027-07-13T22:00:00Z")]
    [InlineData("2027-01-14", "America/New_York", "2027-01-14T05:00:00Z")]
    [InlineData("2027-01-14", "Nowhere/Land", "2027-01-14T00:00:00Z")]
    [InlineData("2027-01-14", null, "2027-01-14T00:00:00Z")]
    [InlineData("2018-11-04", "America/Sao_Paulo", "2018-11-04T03:00:00Z")]
    public void ADay_BeginsWhereSomebodyIs(string day, string? zone, string at)
        => Words.Midnight(DateOnly.Parse(day, System.Globalization.CultureInfo.InvariantCulture), zone).Should().Be(DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture));

    private PageBrowser Browser() => new(this.server.CreateClient());

    private async Task AccountAsync(string id, params string[] groups)
    {
        await new PeopleStore(this.server.Database, "default").SaveAsync(new KnownPerson(new Seat(new PersonRef("local", id), [.. groups.Select(g => Names.TryGroup(g, out var group) ? group : null).OfType<GroupRef>()]), id, null), this.server.Time.Now);
        var store = this.server.Services.GetRequiredService<SignInStore>();
        await store.AcceptAsync(await store.InviteAsync("default", id, this.server.Time.Now, TimeSpan.FromHours(1), "test"), null, this.server.Services.GetRequiredService<Passwords>().Hash(Good), this.server.Time.Now);
    }

    private async Task<PageBrowser> SignedInAsync(string id)
    {
        var browser = this.Browser();
        await browser.GoAsync("/sign-in");
        await browser.SendAsync(new() { ["Name"] = id, ["Password"] = Good });
        browser.Address.Should().Be("/");
        return browser;
    }

    /// <summary>A browser without scripts. It looks at each page it gets: would the policy block something, and could somebody use it with a keyboard and a screen reader?</summary>
    private sealed class PageBrowser(HttpClient client)
    {
        public IHtmlDocument Page { get; set; } = null!;

        public string LastText { get; private set; } = string.Empty;

        public string Address { get; private set; } = "/";

        public string Title => this.Page.Title!;

        public string Text => System.Text.RegularExpressions.Regex.Replace(this.Page.Body!.TextContent, @"\s+", " ");

        public string Alert => this.Page.QuerySelector("[role=alert]")?.TextContent ?? string.Empty;

        public async Task GoAsync(string address, int status = 200)
        {
            using var response = await client.GetAsync(address);
            await this.ShowAsync(response, status);
        }

        public Task ClickAsync(string text)
            => this.GoAsync(this.Page.QuerySelectorAll<IHtmlAnchorElement>("a").First(a => (a.QuerySelector("b") ?? a).TextContent.Trim().StartsWith(text, StringComparison.Ordinal)).GetAttribute("href")!);

        /// <summary>Fills in the form that has the button, or all of the fields, and sends it.</summary>
        public async Task SendAsync(Dictionary<string, string> values, string? button = null, string? at = null)
        {
            if (at is not null)
            {
                await this.GoAsync(at);
            }

            var main = this.Page.QuerySelectorAll<IHtmlFormElement>("form");
            var pressed = button is null ? null : this.Page.QuerySelectorAll<IHtmlButtonElement>("form button").FirstOrDefault(b => b.TextContent.Trim().StartsWith(button, StringComparison.Ordinal));
            (button is null || pressed is not null).Should().BeTrue("there should be a button {0} in {1}", button, this.Text);
            var form = pressed?.Closest("form") as IHtmlFormElement ?? main.First(f => f.GetAttribute("action") != "/sign-out" && !f.HasAttribute("hidden"));
            var fields = new Dictionary<string, string>();
            foreach (var field in form.QuerySelectorAll("input,textarea,select").Where(f => f.GetAttribute("name") is not null))
            {
                fields[field.GetAttribute("name")!] = field switch
                {
                    IHtmlInputElement i => i.Value,
                    IHtmlTextAreaElement t => t.Value,
                    IHtmlSelectElement s => s.Value ?? string.Empty,
                    _ => string.Empty,
                };
            }

            foreach (var (name, value) in values)
            {
                fields.Should().ContainKey(name);
                fields[name] = value;
            }

            if (pressed?.Name is { Length: > 0 } key)
            {
                fields[key] = pressed.Value;
            }

            var to = form.GetAttribute("action") is { Length: > 0 } action ? action.Split('#')[0] : this.Address;
            using var content = new FormUrlEncodedContent(fields);
            using var response = form.Method.Equals("get", StringComparison.OrdinalIgnoreCase) ? await client.GetAsync($"{to}?{await content.ReadAsStringAsync()}") : await client.PostAsync(to, content);
            await this.ShowAsync(response, 200);
        }

        public async Task<int> PostAsync(string to, Dictionary<string, string> fields, string? origin = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, to) { Content = new FormUrlEncodedContent(fields) };
            if (origin is not null)
            {
                request.Headers.Add("Origin", origin);
            }

            using var response = await client.SendAsync(request);
            this.LastText = await response.Content.ReadAsStringAsync();
            return (int)response.StatusCode;
        }

        private async Task ShowAsync(HttpResponseMessage response, int status)
        {
            var html = await response.Content.ReadAsStringAsync();
            ((int)response.StatusCode).Should().Be(status, "{0} {1}", response.RequestMessage!.RequestUri, html);
            this.Address = response.RequestMessage.RequestUri!.PathAndQuery.Split('?') is [var path, var query] && !query.StartsWith("said=", StringComparison.Ordinal) ? $"{path}?{query}" : response.RequestMessage.RequestUri.AbsolutePath;
            this.Page = await new HtmlParser().ParseDocumentAsync(html);

            this.Page.QuerySelectorAll("[style],style,script:not([src]),iframe,[onclick],[onload]").Should().BeEmpty("the policy blocks these");
            this.Page.QuerySelectorAll("h1").Should().ContainSingle("{0} needs one headline", this.Address);
            this.Page.Title.Should().NotBeNullOrWhiteSpace();
            this.Page.DocumentElement.GetAttribute("lang").Should().Be("en");
            this.Text.Should().NotContain("@if").And.NotContain("@foreach").And.NotContain("Processes.Api.");
            foreach (var field in this.Page.QuerySelectorAll("input:not([type=hidden]):not([aria-hidden]),select,textarea"))
            {
                field.Closest("label").Should().NotBeNull("{0} needs a label", field.OuterHtml);
            }

            foreach (var button in this.Page.QuerySelectorAll("button,a"))
            {
                button.TextContent.Trim().Should().NotBeEmpty("{0} needs a name", button.OuterHtml);
            }
        }
    }
}
