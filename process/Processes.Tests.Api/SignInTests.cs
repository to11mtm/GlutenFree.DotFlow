// <copyright file="SignInTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests.Api;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Processes.Api;
using Processes.Api.SignIn;
using Processes.Core;
using Processes.Store;
using Processes.Types;
using static Processes.Tests.Api.Talk;

/// <summary>Signing in, and what somebody could try without being allowed to.</summary>
public sealed class SignInTests : IAsyncLifetime
{
    private const string Good = "seven green garden chairs";

    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("processes-");
    private TestServer server = null!;

    /// <inheritdoc/>
    public Task InitializeAsync()
    {
        this.server = this.Start();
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
    public async Task TheFirstAdministrator_ComesThroughALinkInTheLog_ThatWorksOnce()
    {
        var browser = this.server.CreateClient();
        var link = this.server.Warnings.Should().ContainSingle(w => w.Contains("no administrator", StringComparison.Ordinal)).Subject;
        var token = Regex.Match(link, "welcome#([A-Za-z0-9_-]{43})").Groups[1].Value;

        (await browser.Post("/api/v1/sign-in/invitation", new { token })).Body.GetProperty("isFirst").GetBoolean().Should().BeTrue();
        (await browser.Post("/api/v1/sign-in/invitation/accept", new { token, account = "anna", password = "short" })).Body.Text("code").Should().Be("weakPassword");
        (await browser.Post("/api/v1/sign-in/invitation/accept", new { token, account = "../x", password = Good })).Status.Should().Be(422);
        var many = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => this.server.CreateClient().Post("/api/v1/sign-in/invitation/accept", new { token, account = $"anna{i}", name = "Anna", password = Good })));

        many.Count(m => m.Status == 204).Should().Be(1, "it makes one administrator, however many try at once");
        (await this.server.Services.GetRequiredService<SignInStore>().HasAccountsAsync("default")).Should().BeTrue();
        var admin = await this.SignInAsync((await this.People.ListAsync(10)).Should().ContainSingle().Subject.Seat.Person.Id);
        (await admin.Get("/api/v1/me")).Body.GetProperty("isAdministrator").GetBoolean().Should().BeTrue();
        await using var again = this.Start();
        again.CreateClient();
        again.Warnings.Should().NotContain(w => w.Contains("no administrator", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnInvitation_IsForOneAccount_AndForAWhile()
    {
        await this.AccountAsync("root", admin: true);
        var admin = await this.SignInAsync("root");
        await admin.Put("/api/v1/admin/people/local:tom", new { name = "Tom" });
        async Task<string> Invite() => (await admin.Post("/api/v1/admin/people/local:tom/invite")).Body.Text("link").Split('#')[1];
        var (old, current) = (await Invite(), await Invite());

        (await this.server.CreateClient().Post("/api/v1/sign-in/invitation/accept", new { token = old, password = Good })).Status.Should().Be(404, "there is a newer one");
        (await this.server.CreateClient().Post("/api/v1/sign-in/invitation/accept", new { token = current, password = "tom is the best tom" })).Status.Should().Be(204);
        (await this.server.CreateClient().Post("/api/v1/sign-in/invitation/accept", new { token = current, password = Good })).Status.Should().Be(404, "it was used");

        var late = await Invite();
        this.server.Time.Now += TimeSpan.FromDays(3.1);
        (await this.server.CreateClient().Post("/api/v1/sign-in/invitation/accept", new { token = late, password = Good })).Status.Should().Be(404);
        (await admin.Post("/api/v1/admin/people/local:nobody/invite")).Status.Should().Be(401, "the session of the administrator is over too");
    }

    [Fact]
    public async Task WrongPasswords_GetTheSameAnswer_AndAPauseAfterFive()
    {
        await this.AccountAsync("anna");
        var browser = this.server.CreateClient();
        var wrong = await browser.Post("/api/v1/sign-in/password", new { name = "anna", password = "wrong wrong wrong" });
        var unknown = await browser.Post("/api/v1/sign-in/password", new { name = "nobody", password = Good });
        (wrong.Status, unknown.Status).Should().Be((401, 401));
        wrong.Body.Text("detail").Should().Be(unknown.Body.Text("detail"), "nobody learns which names exist");
        (await browser.Post("/api/v1/sign-in/password", new { name = "  ANNA ", password = Good })).Status.Should().Be(204);

        // The right password is among them, but most of them come too late.
        await Task.WhenAll(Enumerable.Range(0, 30).Select(i => this.server.CreateClient().Post("/api/v1/sign-in/password", new { name = "anna", password = $"guess number {i}" })));
        (await browser.Post("/api/v1/sign-in/password", new { name = "anna", password = Good })).Status.Should().Be(401, "it has a pause");
        this.server.Time.Now += TimeSpan.FromSeconds(31);
        (await browser.Post("/api/v1/sign-in/password", new { name = "anna", password = Good })).Status.Should().Be(204, "nobody can lock her out for good, and only five of the thirty were tried");
    }

    [Fact]
    public async Task TooManyTriesFromOnePlace_AreStopped()
    {
        await using var strict = this.Start(("SignIn:TriesPerMinute", "3"));
        var browser = strict.CreateClient();
        var answers = new List<int>();
        for (var i = 0; i < 5; i++)
        {
            answers.Add((await browser.Post("/api/v1/sign-in/password", new { name = $"n{i}", password = Good })).Status);
        }

        answers.Should().Equal(401, 401, 401, 429, 429);
    }

    [Fact]
    public async Task WhatChangesAboutSomebody_CountsAtOnce()
    {
        await this.AccountAsync("root", admin: true);
        await this.AccountAsync("anna", Owners);
        var (admin, anna, elsewhere) = (await this.SignInAsync("root"), await this.SignInAsync("anna"), await this.SignInAsync("anna"));
        var id = await (await this.server.SystemAsync()).AskAsync(Import("k"));
        (await anna.Get("/api/v1/me/inbox")).Body.Each("tasks", "id").Should().Equal(id);

        await admin.Put("/api/v1/admin/people/local:anna", new { name = "Anna", groups = new[] { "local:cooks" } });
        (await anna.Get("/api/v1/me/inbox")).Body.Each("tasks", "id").Should().BeEmpty();
        (await anna.AnswerAsync(id, "approve")).Status.Should().Be(404);

        (await anna.Post("/api/v1/me/sign-out-elsewhere")).Body.GetProperty("ended").GetInt32().Should().Be(1);
        ((await elsewhere.Get("/api/v1/me")).Status, (await anna.Get("/api/v1/me")).Status).Should().Be((401, 200));
        var unused = await this.SignInAsync("anna");
        (await admin.Post("/api/v1/admin/people/local:anna/switch-off")).Status.Should().Be(200);
        (await anna.Get("/api/v1/me")).Status.Should().Be(401);
        (await this.server.CreateClient().Post("/api/v1/sign-in/password", new { name = "anna", password = Good })).Status.Should().Be(401);
        await admin.Post("/api/v1/admin/people/local:anna/switch-on");
        (await unused.Get("/api/v1/me")).Status.Should().Be(401, "the old sessions don't come back");
        await this.SignInAsync("anna");
    }

    [Fact]
    public async Task ASession_EndsBySigningOut_AndByItself()
    {
        await this.AccountAsync("anna");
        var anna = await this.SignInAsync("anna");
        var cookie = (await this.CookieAsync("anna")).Split(';')[0];
        var copy = this.server.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        copy.DefaultRequestHeaders.Add("Cookie", cookie);
        (await copy.Get("/api/v1/me")).Status.Should().Be(200);
        (await copy.Post("/api/v1/me/sign-out")).Status.Should().Be(204);
        (await copy.Get("/api/v1/me")).Status.Should().Be(401, "a copy of the cookie is worth nothing any more");

        this.server.Time.Now += TimeSpan.FromHours(11.9);
        (await anna.Get("/api/v1/me")).Status.Should().Be(200);
        this.server.Time.Now += TimeSpan.FromHours(0.2);
        (await anna.Get("/api/v1/me")).Status.Should().Be(401);
    }

    [Fact]
    public async Task ASession_EndsWhenItsWayToSignInIsSwitchedOff()
    {
        await this.AccountAsync("anna");
        var cookie = (await this.CookieAsync("anna")).Split(';')[0];
        foreach (var (accounts, status) in new[] { ("true", 200), ("false", 401) })
        {
            await using var other = this.Start([("PublicUrl", "http://localhost"), ("SignIn:Accounts:Enabled", accounts), .. Company]);
            var browser = other.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            browser.DefaultRequestHeaders.Add("Cookie", cookie);
            (await browser.Get("/api/v1/me")).Status.Should().Be(status);
        }
    }

    [Fact]
    public async Task TheCookie_IsOutOfReach_ForScriptsAndOtherSites()
    {
        await this.AccountAsync("anna");
        (await this.CookieAsync("anna")).Should().StartWith("processes=").And.ContainEquivalentOf("httponly").And.ContainEquivalentOf("samesite=lax").And.ContainEquivalentOf("path=/");
        await using var secure = this.Start(("PublicUrl", "https://approvals.example"));
        (await this.CookieAsync("anna", secure)).Should().StartWith("__Host-processes=").And.ContainEquivalentOf("; secure").And.NotContainEquivalentOf("domain=");
    }

    [Fact]
    public async Task BehindAProxyThatTakesHttps_PagesWork_AlsoIfItDoesntSaySo()
    {
        await this.AccountAsync("anna");
        await using var behind = this.Start(("PublicUrl", "https://approvals.example"));
        var proxy = behind.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        using var page = await proxy.GetAsync("/sign-in");
        page.EnsureSuccessStatusCode();
        page.Headers.GetValues("Set-Cookie").Should().OnlyContain(c => c.StartsWith("__Host-", StringComparison.Ordinal) && c.Contains("; secure", StringComparison.OrdinalIgnoreCase));
        var secret = Regex.Match(await page.Content.ReadAsStringAsync(), "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        using var form = new HttpRequestMessage(HttpMethod.Post, "/sign-in") { Content = new FormUrlEncodedContent([new("_handler", "password"), new("__RequestVerificationToken", secret), new("Name", "anna"), new("Password", Good)]) };
        form.Headers.Add("Cookie", page.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));
        form.Headers.Add("Origin", "https://approvals.example");
        using var entered = await proxy.SendAsync(form);
        entered.StatusCode.Should().Be(System.Net.HttpStatusCode.OK, "it leads to the inbox, and from there to the sign-in page again: this client keeps no cookies");
        entered.RequestMessage!.RequestUri!.PathAndQuery.Should().Be("/sign-in");
    }

    [Theory]
    [InlineData("Origin", "https://evil.example", 403)]
    [InlineData("Origin", "null", 403)]
    [InlineData("Origin", "http://localhost.evil.example", 403)]
    [InlineData("Sec-Fetch-Site", "cross-site", 403)]
    [InlineData("Sec-Fetch-Site", "same-site", 403)]
    [InlineData("Origin", "http://localhost", 200)]
    [InlineData("Sec-Fetch-Site", "same-origin", 200)]
    public async Task APageOfAnotherSite_CantDoAnything(string header, string value, int status)
    {
        await this.AccountAsync("anna");
        var anna = await this.SignInAsync("anna");
        anna.DefaultRequestHeaders.Add(header, value);
        (await anna.Post("/api/v1/me/sign-out-elsewhere")).Status.Should().Be(status);
        (await anna.Get("/api/v1/me")).Status.Should().Be(200);
    }

    [Fact]
    public async Task ANewPassword_NeedsTheOldOne_AndEndsOtherSessions()
    {
        await this.AccountAsync("anna");
        var (anna, thief) = (await this.SignInAsync("anna"), await this.SignInAsync("anna"));
        (await anna.Post("/api/v1/me/password", new { old = "not the old one", @new = "a very different one" })).Body.Text("code").Should().Be("wrongPassword");
        (await anna.Post("/api/v1/me/password", new { old = Good, @new = "aaaaaaaaaaaaaaaa" })).Body.Text("code").Should().Be("weakPassword");
        (await anna.Post("/api/v1/me/password", new { old = Good, @new = "a very different one" })).Status.Should().Be(204);
        ((await anna.Get("/api/v1/me")).Status, (await thief.Get("/api/v1/me")).Status).Should().Be((200, 401));
        (await this.server.CreateClient().Post("/api/v1/sign-in/password", new { name = "anna", password = Good })).Status.Should().Be(401);
    }

    [Fact]
    public async Task WithoutSignIn_OnlyFromThisComputer_AndAnswersAreNotVerified()
    {
        await using var trial = this.Start(("SignIn:None:Enabled", "true"));
        await this.People.SaveAsync(Known("anna", Owners), DateTimeOffset.UtcNow);
        var id = await (await trial.SystemAsync()).AskAsync(Import("k"));
        var browser = trial.CreateClient();
        (await browser.Get("/api/v1/sign-in")).Body.Each("people", "person").Should().Equal("local:anna");
        (await browser.Post("/api/v1/sign-in/password", new { name = "anna", password = Good })).Status.Should().Be(404, "there is no other way beside it");
        foreach (var (header, value) in new[] { ("X-Forwarded-For", "10.1.1.1"), ("Host", "evil.example") })
        {
            var stranger = trial.CreateClient();
            stranger.DefaultRequestHeaders.Add(header, value);
            (await stranger.Post("/api/v1/sign-in/none", new { person = "local:anna" })).Status.Should().Be(401, header);
            (await stranger.Get("/api/v1/sign-in")).Body.TryGetProperty("people", out _).Should().BeFalse();
        }

        (await browser.Post("/api/v1/sign-in/none", new { person = "local:nobody" })).Status.Should().Be(401);
        (await browser.Post("/api/v1/sign-in/none", new { person = "local:anna" })).Status.Should().Be(204);
        (await browser.Get("/api/v1/me")).Body.GetProperty("verified").GetBoolean().Should().BeFalse();
        (await browser.AnswerAsync(id, "approve")).Status.Should().Be(200);
        (await new TaskStore(trial.Database, "default").ReadAsync(Guid.Parse(id)))!.Events.OfType<TaskAnswered>().Should().ContainSingle().Which.Verified.Should().BeFalse();

        // Once real sign-in is switched on, nobody stays in without it.
        var secret = await trial.Services.GetRequiredService<SignInStore>().StartAsync("default", new PersonRef("local", "anna"), "none", false, trial.Time.Now, TimeSpan.FromHours(1));
        secret.Should().NotBeNull();
        var cookie = (await browser.SendRawAsync("/api/v1/sign-in/none", new { person = "local:anna" })).Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        var after = this.server.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        after.DefaultRequestHeaders.Add("Cookie", cookie);
        (await after.Get("/api/v1/me")).Status.Should().Be(401);
    }

    [Fact]
    public async Task ADeputy_DecidesForSomebodyWhoIsAway_AndOnlyThen()
    {
        await this.AccountAsync("anna", Owners);
        await this.AccountAsync("tom");
        var (anna, tom, system) = (await this.SignInAsync("anna"), await this.SignInAsync("tom"), await this.server.SystemAsync());
        var (first, second, hers) = (await system.AskAsync(Import("1")), await system.AskAsync(Import("2")), await system.AskAsync(Import("3", askedBy: "local:anna")));
        var now = this.server.Time.Now;
        object Away(string deputy, double from, double until) => new { deputy, from = now.AddHours(from), until = now.AddHours(until) };

        (await anna.Put("/api/v1/me/absence", Away("local:anna", 0, 5))).Status.Should().Be(422);
        (await anna.Put("/api/v1/me/absence", Away("local:nobody", 0, 5))).Status.Should().Be(422);
        (await anna.Put("/api/v1/me/absence", Away("local:tom", 5, 1))).Status.Should().Be(422);
        (await anna.Put("/api/v1/me/absence", Away("local:tom", 1, 5))).Body.GetProperty("absence").Text("deputyName").Should().Be("tom");
        (await tom.Get("/api/v1/me/inbox")).Body.Each("tasks", "id").Should().BeEmpty("she is still here");

        this.server.Time.Now += TimeSpan.FromHours(2);
        (await tom.Get("/api/v1/me")).Body.GetProperty("standsInFor").EnumerateArray().Select(e => e.GetString()).Should().Equal("local:anna");
        (await tom.Get("/api/v1/me/inbox")).Body.Each("tasks", "id").Should().BeEquivalentTo(first, second);
        (await tom.AnswerAsync(first, "approve", onBehalfOf: "local:anna")).Status.Should().Be(200);
        (await tom.AnswerAsync(hers, "approve")).Status.Should().NotBe(200, "she couldn't do it herself");
        var answer = (await new TaskStore(this.server.Database, "default").ReadAsync(Guid.Parse(first)))!.Task.Answers.Single();
        (answer.By.Id, answer.For.Id).Should().Be(("tom", "anna"));

        (await anna.SendAsync(HttpMethod.Delete, "/api/v1/me/absence")).Status.Should().Be(204);
        (await tom.AnswerAsync(second, "approve")).Status.Should().Be(404);
        await anna.Put("/api/v1/me/absence", Away("local:tom", 0, 50));
        (await tom.Get("/api/v1/me/inbox")).Body.Each("tasks", "id").Should().Equal(second);
        await this.People.SwitchAsync(new PersonRef("local", "anna"), true, now, "test");
        (await tom.Get("/api/v1/me/inbox")).Body.Each("tasks", "id").Should().BeEmpty("nobody stands in for somebody who left");
    }

    [Fact]
    public async Task OnlyAdministrators_ChangePeople_AndNotThemselvesAway()
    {
        await this.AccountAsync("root", admin: true);
        await this.AccountAsync("anna", Owners);
        await this.AccountAsync("eve", "local:auditors");
        var (admin, anna, auditor) = (await this.SignInAsync("root"), await this.SignInAsync("anna"), await this.SignInAsync("eve"));
        var id = await (await this.server.SystemAsync()).AskAsync(Import("k"));
        foreach (var person in new[] { anna, auditor })
        {
            (await person.Get("/api/v1/admin/people")).Status.Should().Be(403);
            (await person.Put("/api/v1/admin/people/local:anna", new { name = "Anna", groups = new[] { "local:administrators" } })).Status.Should().Be(403);
        }

        (await auditor.Get($"/api/v1/me/tasks/{id}")).Status.Should().Be(200);
        (await auditor.AnswerAsync(id, "approve")).Status.Should().Be(403, "reading is all they may");
        (await auditor.Post($"/api/v1/me/tasks/{id}/refresh")).Status.Should().Be(403);
        (await admin.Post($"/api/v1/me/tasks/{id}/refresh")).Status.Should().Be(200);

        (await admin.Post("/api/v1/admin/people/local:root/switch-off")).Body.Text("code").Should().Be("yourself");
        (await admin.SendAsync(HttpMethod.Delete, "/api/v1/admin/people/local:root")).Body.Text("code").Should().Be("yourself");
        (await admin.Put("/api/v1/admin/people/local:root", new { name = "Root" })).Body.Text("code").Should().Be("yourself");
        this.server.Time.Now += TimeSpan.FromSeconds(1);
        (await admin.SendAsync(HttpMethod.Delete, "/api/v1/admin/people/local:anna")).Status.Should().Be(200);
        (await admin.Put("/api/v1/admin/people/local:anna", new { name = "Another Anna" })).Body.Text("code").Should().Be("erased", "she would get the history of the first one");
        (await admin.Get("/api/v1/admin/people")).Body.Each("people", "person").Should().BeEquivalentTo("local:root", "local:eve");

        var log = (await admin.Get("/api/v1/admin/people/log")).Body;
        log.Each("lines", "what").Take(2).Should().BeEquivalentTo("erased", "switched off");
        log.ToString().Should().NotContain("Anna", "names can be erased, and the log can't");
    }

    [Fact]
    public async Task WhenSomebodyLeaves_TheirTasksGoToWhoeverIsNamedNow()
    {
        await this.AccountAsync("root", admin: true);
        await this.People.SaveAsync(Known("anna"), DateTimeOffset.UtcNow);
        var ci = await this.server.SystemAsync("ci", mayPublish: true);
        object Type(string who) => new { definition = new { name = "one", title = "T", who = new { people = new[] { who } }, within = "9d", answers = new[] { new { key = "ok", text = "OK", agrees = true } } }, page = "text x" };
        await ci.Put("/api/v1/types/one", Type("local:anna"));
        var id = await ci.AskAsync(new { type = "one", key = "a", values = new { } });
        var admin = await this.SignInAsync("root");

        (await admin.Post("/api/v1/admin/people/local:anna/switch-off")).Body.GetProperty("stillNamedBy").EnumerateArray().Select(e => e.GetString()).Should().Equal(id);
        await admin.Post("/api/v1/admin/people/local:anna/switch-on");
        await ci.Put("/api/v1/types/one", Type("local:tom"));
        (await admin.Post("/api/v1/admin/people/local:anna/switch-off")).Body.GetProperty("stillNamedBy").GetArrayLength().Should().Be(0);
        (await this.server.Person("local:tom").Get("/api/v1/me/inbox")).Body.Each("tasks", "id").Should().Equal(id);
    }

    [Fact]
    public async Task ErasingSomebody_LooksAfterTheirTasksToo()
    {
        await this.AccountAsync("root", admin: true);
        await this.People.SaveAsync(Known("anna"), DateTimeOffset.UtcNow);
        var ci = await this.server.SystemAsync("ci", mayPublish: true);
        object Type(string name, string who) => new { definition = new { name, title = "T", who = new { people = new[] { who } }, within = "9d", answers = new[] { new { key = "ok", text = "OK", agrees = true } } }, page = "text x" };
        var ids = new List<string>();
        foreach (var name in new[] { "one", "two" })
        {
            await ci.Put($"/api/v1/types/{name}", Type(name, "local:anna"));
            ids.Add(await ci.AskAsync(new { type = name, key = name, values = new { } }));
        }

        await ci.Put("/api/v1/types/one", Type("one", "local:tom"));
        var admin = await this.SignInAsync("root");
        var (status, body) = await admin.SendAsync(HttpMethod.Delete, "/api/v1/admin/people/local:anna");
        status.Should().Be(200);
        body.GetProperty("stillNamedBy").EnumerateArray().Select(e => e.GetString()).Should().Equal(ids[1]);
        (await this.server.Person("local:tom").Get("/api/v1/me/inbox")).Body.Each("tasks", "id").Should().Equal(ids[0]);
        (await admin.SendAsync(HttpMethod.Delete, "/api/v1/admin/people/local:anna")).Status.Should().Be(404);
    }

    [Theory]
    [InlineData("SignIn:Sso:local:Authority", "https://x.example", "another name")]
    [InlineData("SignIn:Sso:company:Authority", "http://x.example", "https://")]
    [InlineData("SignIn:Sso:company:ClientId", "x", "Authority")]
    [InlineData("SignIn:Accounts:Enabled", "false", "Nobody could sign in")]
    [InlineData("Access:Administrators:0", "administrators", "provider:id")]
    [InlineData("Groups:owners:0", "local:x", "another provider")]
    [InlineData("PublicUrl", "approvals", "whole address")]
    public void ASettingThatCantWork_IsNamed(string name, string value, string says)
        => FluentActions.Invoking(() => Settings((name, value))).Should().Throw<InvalidOperationException>().WithMessage($"*{says}*");

    [Fact]
    public void WithoutSignIn_NothingElseIsPossible()
        => FluentActions.Invoking(() => Settings([("SignIn:None:Enabled", "true"), ("PublicUrl", "https://a.example"), .. Company])).Should().Throw<InvalidOperationException>().WithMessage("*can't be combined*");

    [Theory]
    [InlineData("/tasks/1?x=2", "/tasks/1?x=2")]
    [InlineData("//evil.example", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData("https://evil.example", "/")]
    [InlineData("/\t/evil.example", "/")]
    [InlineData(null, "/")]
    public void AfterSigningIn_PeopleStayOnThisServer(string? to, string goes) => SignInRoutes.Local(to).Should().Be(goes);

    [Fact]
    public void WhatASignInServerSays_IsReadWithCare()
    {
        var sso = Settings([("PublicUrl", "https://a.example"), .. Company]).Sso.Single();
        (KnownPerson? Person, bool KnowsGroups, string? Problem) Read(params (string Type, string Value)[] claims) => Sso.Read(new ClaimsPrincipal(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)))), sso);

        var (person, _, _) = Read(("sub", "42"), ("name", "Anna"), ("email", "anna@example.com"), ("groups", "a"), ("groups", "a"), ("groups", "b"));
        (Names.Of(person!.Seat.Person), person.Name, person.Email).Should().Be(("company:42", "Anna", "anna@example.com"));
        person.Seat.Groups.Select(Names.Of).Should().Equal("company:a", "company:b");
        Read(("sub", "42"), ("email", "boss@example.com"), ("email_verified", "false")).Person!.Email.Should().BeNull("nobody checked that it is theirs");
        Read(("name", "Anna")).Problem.Should().Be(SignInProblems.Unknown);
        Read(("sub", "42"), ("_claim_names", "{\"groups\":\"src1\"}")).Problem.Should().Be(SignInProblems.Groups);
    }

    [Fact]
    public async Task GroupsOfAProvider_CanBeOurs_AndThoseGivenHereStay()
    {
        await using var with = this.Start([("PublicUrl", "http://localhost"), ("Groups:data-owners:0", "company:guid-1"), .. Company]);
        var (sessions, people) = (with.Services.GetRequiredService<Sessions>(), new PeopleStore(with.Database, "default"));
        var anna = new KnownPerson(new Seat(new PersonRef("company", "42"), [new GroupRef("company", "guid-1")]), "Anna", "anna@example.com");
        async Task<IEnumerable<string>> Groups() => (await people.FindAsync(anna.Seat.Person))!.Seat.Groups.Select(Names.Of);

        (await sessions.StartAsync(anna, true, "company", default)).Should().NotBeNull();
        (await Groups()).Should().BeEquivalentTo("company:guid-1", Owners);
        await people.SaveAsync(anna with { Seat = anna.Seat with { Groups = [new GroupRef("local", "auditors")] } }, DateTimeOffset.UtcNow);
        await sessions.StartAsync(anna with { Seat = anna.Seat with { Groups = [] }, Email = null }, true, "company", default);
        (await Groups()).Should().Equal("local:auditors");
        (await people.FindAsync(anna.Seat.Person))!.Email.Should().Be("anna@example.com", "the server didn't send one, which doesn't mean there is none");
        await people.SwitchAsync(anna.Seat.Person, true, DateTimeOffset.UtcNow, "test");
        (await sessions.StartAsync(anna, true, "company", default)).Should().BeNull();
    }

    // Kerberos or NTLM with whoever runs the tests, over a real connection.
    [Fact]
    public async Task WithWindows_WhoeverUsesTheComputerIsSignedIn()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await using var windows = this.Start(("SignIn:Windows:Enabled", "true"));
        windows.UseKestrel(0);
        windows.StartServer();
        using var handler = new HttpClientHandler { UseDefaultCredentials = true, AllowAutoRedirect = false };
        using var browser = new HttpClient(handler) { BaseAddress = windows.ClientOptions.BaseAddress };
        using (var entered = await browser.GetAsync("/api/v1/sign-in/windows?returnTo=//evil.example"))
        {
            ((int)entered.StatusCode, entered.Headers.Location?.OriginalString).Should().Be((302, "/"));
        }

        var me = (await browser.Get("/api/v1/me")).Body;
        me.Text("person").Should().Be("ad:" + System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value);
        me.GetProperty("verified").GetBoolean().Should().BeTrue();
        using var stranger = new HttpClient { BaseAddress = browser.BaseAddress };
        (await stranger.GetAsync("/api/v1/sign-in/windows")).StatusCode.Should().Be(System.Net.HttpStatusCode.Unauthorized);
    }

    private static (string, string)[] Company => [("SignIn:Sso:company:Authority", "https://login.example"), ("SignIn:Sso:company:ClientId", "processes"), ("SignIn:Sso:company:ClientSecret", "s")];

    private PeopleStore People => new(this.server.Database, "default");

    private static SignInSettings Settings(params (string Name, string Value)[] settings) => new(new ConfigurationBuilder().AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Name, s.Value))).Build());

    private static KnownPerson Known(string id, params string[] groups) => new(new Seat(new PersonRef("local", id), [.. groups.Select(g => Names.TryGroup(g, out var group) ? group : null).OfType<GroupRef>()]), id, $"{id}@example.com");

    private TestServer Start(params (string Name, string Value)[] more) => new([("Database:Kind", "sqlite"), ("Database:File", Path.Combine(this.folder.FullName, "p.db")), .. more]);

    private Task AccountAsync(string id, bool admin) => this.AccountAsync(id, "local:administrators");

    private async Task AccountAsync(string id, params string[] groups)
    {
        await this.People.SaveAsync(Known(id, groups), this.server.Time.Now);
        var store = this.server.Services.GetRequiredService<SignInStore>();
        var token = await store.InviteAsync("default", id, this.server.Time.Now, TimeSpan.FromHours(1), "test");
        (await store.AcceptAsync(token, null, this.server.Services.GetRequiredService<Passwords>().Hash(Good), this.server.Time.Now)).Should().NotBeNull();
    }

    private async Task<HttpClient> SignInAsync(string id)
    {
        var browser = this.server.CreateClient();
        (await browser.Post("/api/v1/sign-in/password", new { name = id, password = Good })).Status.Should().Be(204);
        return browser;
    }

    private async Task<string> CookieAsync(string id, TestServer? at = null)
        => (await (at ?? this.server).CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(at is null ? "http://localhost" : "https://localhost") }).SendRawAsync("/api/v1/sign-in/password", new { name = id, password = Good })).Headers.GetValues("Set-Cookie").Single();
}
