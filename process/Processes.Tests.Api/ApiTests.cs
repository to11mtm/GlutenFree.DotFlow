// <copyright file="ApiTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests.Api;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Processes.Api;
using Processes.Store;
using static Processes.Tests.Api.Talk;

/// <summary>Who may do what, what is refused and how it is said. On SQLite; what depends on the database is in the store's own tests.</summary>
public sealed class ApiTests : IAsyncDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("processes-");
    private readonly TestServer server;

    public ApiTests() => this.server = this.Start();

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await this.server.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        this.folder.Delete(recursive: true);
    }

    // A new route without a rule would be open to everybody. It has to have one, or be named here.
    [Fact]
    public async Task EveryRoute_HasARule_AndRefusesStrangers()
    {
        string[] open =
        [
            "/health/live", "/health/ready", "/api/v1/sign-in", "/api/v1/sign-in/password", "/api/v1/sign-in/invitation", "/api/v1/sign-in/invitation/accept",
            "/sign-in", "/welcome", "/problem/{Code:int}", Processes.Api.Pages.Site.CssPath, Processes.Api.Pages.Site.JsPath,
        ];
        var client = this.server.CreateClient(new() { AllowAutoRedirect = false });
        var routes = this.server.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        routes.Should().HaveCountGreaterThan(55);
        foreach (var route in routes)
        {
            var path = "/" + route.RoutePattern.RawText!.Trim('/');
            if (path == "/_framework/opaque-redirect")
            {
                continue; // Blazor's own. It only goes to addresses that this server encrypted.
            }

            var anonymous = route.Metadata.GetMetadata<IAllowAnonymous>() is not null;
            anonymous.Should().Be(open.Contains(path), $"{path} is open on purpose or not at all");
            if (anonymous)
            {
                continue;
            }

            route.Metadata.GetOrderedMetadata<IAuthorizeData>().Should().Contain(a => a.Policy != null, $"{path} needs a rule");
            var method = route.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods[0];
            path = path.Replace("{id:guid}", Guid.NewGuid().ToString(), StringComparison.OrdinalIgnoreCase);
            if (!path.StartsWith("/api/", StringComparison.Ordinal))
            {
                using var page = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
                ((int)page.StatusCode, page.Headers.Location?.OriginalString.Split('?')[0]).Should().Be((302, "/sign-in"), $"{method} {path}");
                continue;
            }

            var (status, _) = await client.SendAsync(new HttpMethod(method), path.Replace("{name}", "x", StringComparison.Ordinal).Replace("{person}", "local:x", StringComparison.Ordinal), method == "GET" ? null : new { });
            status.Should().Be(401, $"{method} {path}");
        }
    }

    [Fact]
    public async Task PeopleAndSystems_CantTakeEachOthersPlace()
    {
        var system = await this.server.SystemAsync();
        (await system.Get("/api/v1/me/inbox")).Status.Should().Be(403);
        (await this.server.Person("local:anna", Owners).Post("/api/v1/tasks", Import("k"))).Status.Should().Be(403);
        (await system.Put("/api/v1/types/x", new { definition = new { }, page = "text x" })).Status.Should().Be(403, "it may not publish");
    }

    [Fact]
    public async Task AKey_StopsWorking_WhenItIsReplacedOrSwitchedOff()
    {
        var old = await this.server.SystemAsync("erp");
        (await old.Get("/api/v1/types")).Status.Should().Be(200);
        var current = await this.server.SystemAsync("erp");
        (await old.Get("/api/v1/types")).Status.Should().Be(401);
        (await current.Get("/api/v1/types")).Status.Should().Be(200);
        await this.server.Services.GetRequiredService<SystemStore>().RemoveAsync("default", "erp", DateTimeOffset.UtcNow);
        (await current.Get("/api/v1/types")).Status.Should().Be(401);

        var made = this.server.CreateClient();
        made.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "prk_made-up");
        (await made.Get("/api/v1/types")).Status.Should().Be(401);
    }

    [Fact]
    public async Task ASystem_SeesOnlyItsOwnTasks_AndUsesOnlyItsTypes()
    {
        var (dotflow, other) = (await this.server.SystemAsync(), await this.server.SystemAsync("other", types: ["release-approval"]));
        var id = await dotflow.AskAsync(Import("k"));

        (await other.Get($"/api/v1/tasks/{id}")).Status.Should().Be(404);
        (await other.Post($"/api/v1/tasks/{id}/withdraw", new { text = "x" })).Status.Should().Be(404);
        (await other.Post($"/api/v1/tasks/{id}/refresh")).Status.Should().Be(404);
        (await other.Post("/api/v1/tasks", Import("k"))).Body.Text("code").Should().Be("unknownType");
        (await other.Post("/api/v1/tasks", Release("k"))).Status.Should().Be(201, "keys belong to a system, so they can be equal");
    }

    [Theory]
    [InlineData("""{"type":"import-approval","key":"k","values":{},"subjekt":"x"}""", 400, "invalid", "subjekt")]
    [InlineData("""{"type":"import-approval","key":"k"}""", 400, "invalid", "values")]
    [InlineData("""{"type":"import-approval","key":"k","values":{"a":1,"a":2}}""", 400, "invalid")]
    [InlineData("""{"type":"import-approval","key":" ","values":{}}""", 422, "invalid")]
    [InlineData("""{"type":"import-approval","key":"a\u0000b","values":{}}""", 422, "invalid")]
    [InlineData("""{"type":"import-approval","key":"k","values":[1]}""", 422, "invalid")]
    [InlineData("""{"type":"import-approval","key":"k","values":{},"askedBy":"anna"}""", 422, "invalid")]
    [InlineData("""{"type":"nothing","key":"k","values":{}}""", 422, "unknownType")]
    [InlineData("""{"type":"import-approval","key":"k","values":{},"answerTo":"https://evil.example/"}""", 422, "addressNotAllowed")]
    [InlineData("nonsense", 400, "invalid")]
    public async Task WhatMakesNoSense_IsRefused(string body, int status, string code, string says = " ")
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        var (was, problem) = await (await this.server.SystemAsync()).Post("/api/v1/tasks", content);
        was.Should().Be(status);
        problem.Text("code").Should().Be(code);
        problem.Text("detail").Should().NotBeEmpty().And.Contain(says);
        problem.ToString().Should().NotContain("Processes.", "the names of the program help nobody");
        this.server.Errors.Should().BeEmpty("a wrong request isn't an error of the server");
    }

    [Fact]
    public async Task ATask_WhoseValuesAreMissing_CanStillBeDecided()
    {
        var dotflow = await this.server.SystemAsync();
        var (status, asked) = await dotflow.Post("/api/v1/tasks", new { type = "import-approval", key = "k", values = new { rows = 5 } });
        status.Should().Be(201);
        asked.GetProperty("problems").GetArrayLength().Should().BeGreaterThan(3);

        var anna = this.server.Person("local:anna", Owners);
        var (_, task) = await anna.Get($"/api/v1/me/tasks/{asked.Text("id")}");
        task.GetProperty("values").GetProperty("rows").GetInt32().Should().Be(5, "the values are shown as they are when the page can't");
        (await anna.AnswerAsync(asked.Text("id"), "approve")).Status.Should().Be(200);
    }

    [Fact]
    public async Task SomebodyWhoIsntAsked_DoesntEvenLearnThatThereIsATask()
    {
        var id = await (await this.server.SystemAsync()).AskAsync(Import("k", askedBy: "local:sam"));
        var stranger = this.server.Person("local:tom", "local:cooks");
        (await stranger.Get($"/api/v1/me/tasks/{id}")).Status.Should().Be(404);
        (await stranger.AnswerAsync(id, "approve")).Status.Should().Be(404);
        (await stranger.Post($"/api/v1/me/tasks/{id}/comments", new { text = "x" })).Status.Should().Be(404);
        (await stranger.Post($"/api/v1/me/tasks/{id}/hand-over", new { to = "local:tom" })).Status.Should().Be(404);
        (await this.server.Person("ad:sam").Get($"/api/v1/me/tasks/{id}")).Status.Should().Be(404, "the same name from another provider is somebody else");
    }

    [Fact]
    public async Task AnAnswer_IsForWhatWasSeen()
    {
        var id = await (await this.server.SystemAsync()).AskAsync(Import("k"));
        var anna = this.server.Person("local:anna", Owners);
        var (status, problem) = await anna.Post($"/api/v1/me/tasks/{id}/answer", new { outcome = "approve", content = "sha256:something-else" });
        status.Should().Be(422);
        problem.Text("detail").Should().Contain("Load it again");
        (await anna.AnswerAsync(id, "reject")).Body.Text("code").Should().Be("reasonMissing");
        (await anna.AnswerAsync(id, "maybe")).Body.Text("code").Should().Be("unknownOutcome");
    }

    [Fact]
    public async Task HandingOver_AndCommenting()
    {
        var id = await (await this.server.SystemAsync()).AskAsync(Import("k"));
        var (anna, tom) = (this.server.Person("local:anna", Owners), this.server.Person("local:tom"));
        (await anna.Post($"/api/v1/me/tasks/{id}/comments", new { text = "Tom knows more" })).Status.Should().Be(200);
        (await anna.Post($"/api/v1/me/tasks/{id}/hand-over", new { to = "tom" })).Status.Should().Be(422);
        (await anna.Post($"/api/v1/me/tasks/{id}/hand-over", new { to = "local:tom" })).Status.Should().Be(200);

        (await anna.Get("/api/v1/me/inbox")).Body.GetProperty("tasks").GetArrayLength().Should().Be(0);
        var (_, task) = await tom.Get($"/api/v1/me/tasks/{id}");
        task.Each("history", "what").Should().Equal("created", "opened", "commented", "handed-over");
        (await tom.AnswerAsync(id, "approve")).Status.Should().Be(200);
    }

    [Fact]
    public async Task WithdrawingAndFinishing()
    {
        var dotflow = await this.server.SystemAsync();
        var (gone, done) = (await dotflow.AskAsync(Import("a")), await dotflow.AskAsync(Import("b")));
        (await dotflow.Post($"/api/v1/tasks/{gone}/withdraw", new { text = "The run was cancelled" })).Body.Text("status").Should().Be("withdrawn");
        (await dotflow.Post($"/api/v1/tasks/{gone}/withdraw", new { text = "again" })).Status.Should().Be(200);
        (await dotflow.Post($"/api/v1/tasks/{done}/finished")).Status.Should().Be(422, "nobody decided yet");
        await this.server.Person("local:anna", Owners).AnswerAsync(done, "approve");
        (await dotflow.Post($"/api/v1/tasks/{done}/finished")).Body.GetProperty("workFinished").GetBoolean().Should().BeTrue();
        (await dotflow.Post($"/api/v1/tasks/{done}/withdraw", new { text = "x" })).Body.Text("code").Should().Be("ended");
    }

    [Fact]
    public async Task Publishing_ChecksCounts_AndKeepsOldVersions()
    {
        var ci = await this.server.SystemAsync("ci", mayPublish: true);
        object Type(string who, string page = "input a text\ntitle About {{a}}\ntext {{a}}", bool open = false, object? more = null) => new
        {
            definition = new { name = "small", title = "Small", who = new { people = new[] { who } }, within = "2d", answers = new[] { new { key = "yes", text = "Yes, {{a}}", agrees = true } }, examples = new[] { new { name = "One", values = new { a = "x" } } }, refreshEvery = more },
            page,
            useForOpenTasks = open,
        };

        (await ci.Put("/api/v1/types/small", Type("local:anna", page: "text {{b}}"))).Body.GetProperty("problems").EnumerateArray().Select(p => p.Text("where")).Should().Contain("page line 1");
        (await ci.Put("/api/v1/types/other", Type("local:anna"))).Status.Should().Be(422, "the address has another name");
        (await ci.Put("/api/v1/types/small", Type("anna"))).Body.ToString().Should().Contain("isn't a person").And.NotContain("Processes.");
        (await ci.Get("/api/v1/types/small")).Status.Should().Be(404, "nothing wrong was published");

        var (_, first) = await ci.Put("/api/v1/types/small", Type("local:anna"));
        (first.GetProperty("version").GetInt32(), first.GetProperty("isNew").GetBoolean()).Should().Be((1, true));
        (await ci.Put("/api/v1/types/small", Type("local:anna"))).Body.GetProperty("isNew").GetBoolean().Should().BeFalse();
        var id = await ci.AskAsync(new { type = "small", key = "k", values = new { a = "one" } });

        var (_, second) = await ci.Put("/api/v1/types/small", Type("local:tom", page: "input a text\ntitle New {{a}}", open: true));
        (second.GetProperty("version").GetInt32(), second.GetProperty("openTasksChanged").GetInt32()).Should().Be((2, 1));
        (await this.server.Person("local:anna").Get($"/api/v1/me/tasks/{id}")).Status.Should().Be(404);
        var (_, task) = await this.server.Person("local:tom").Get($"/api/v1/me/tasks/{id}");
        task.Text("title").Should().Be("About one", "only who decides changes, not what is shown");
        task.GetProperty("page").GetArrayLength().Should().Be(1);
        (await ci.Get("/api/v1/types/small?version=1")).Body.GetProperty("definition").GetProperty("who").ToString().Should().Contain("local:anna");
        (await ci.Get("/api/v1/types")).Body.EnumerateArray().Select(t => t.Text("name")).Should().Equal("import-approval", "release-approval", "small");
    }

    [Fact]
    public async Task WhoDecides_CanComeFromTheValues_AndBeLookedUpAgain()
    {
        var ci = await this.server.SystemAsync("ci", mayPublish: true);
        await ci.Put("/api/v1/types/holiday", new
        {
            definition = new { name = "holiday", title = "Holiday", who = new { fromValue = "manager" }, within = "2d", answers = new[] { new { key = "yes", text = "Yes", agrees = true } }, examples = new[] { new { name = "One", values = new { manager = "local:tom" } } } },
            page = "input manager text\ntext Two weeks",
        });
        (await ci.Post("/api/v1/tasks", new { type = "holiday", key = "k", values = new { manager = "Tom" } })).Body.Text("detail").Should().Contain("manager");
        var id = await ci.AskAsync(new { type = "holiday", key = "k", askedBy = "local:sam", values = new { manager = "local:tom" } });

        (await ci.Post($"/api/v1/tasks/{id}/refresh", new { values = new { manager = "local:priya" } })).Status.Should().Be(200);
        (await this.server.Person("local:tom").Get("/api/v1/me/inbox/count")).Body.GetProperty("count").GetInt32().Should().Be(0);
        (await this.server.Person("local:priya").Get("/api/v1/me/inbox/count")).Body.GetProperty("count").GetInt32().Should().Be(1);
        (await this.server.Person("local:priya").Post($"/api/v1/me/tasks/{id}/refresh")).Status.Should().Be(403);
        (await this.server.Person("local:sam").Post($"/api/v1/me/tasks/{id}/refresh")).Status.Should().Be(200, "whoever asked may");
    }

    [Fact]
    public async Task TheAddressForTheAnswer_IsSecret_AndSurvivesARestart()
    {
        var id = await (await this.server.SystemAsync()).AskAsync(Import("k", answerTo: Signal));
        var system = await this.server.SystemAsync();
        (await system.Get($"/api/v1/tasks/{id}")).Body.ToString().Should().NotContain("dfsignal1_");
        (await this.server.Person("local:anna", Owners).Get($"/api/v1/me/tasks/{id}")).Body.ToString().Should().NotContain("dfsignal1_");
        var stored = (await new TaskStore(this.server.Database, "default").ReadAsync(Guid.Parse(id)))!;
        stored.AnswerTo.Should().NotContain("dfsignal1_");
        await this.server.DisposeAsync();

        await using var again = this.Start();
        again.Services.GetRequiredService<AnswerAddresses>().Read(stored.AnswerTo!).Should().Be(Signal);
        (await new TypeStore(again.Database, "default").CurrentAsync("import-approval")).Should().Be(1, "the same files again are the same version");
    }

    [Fact]
    public async Task AWrongTypeInTheFolder_StopsTheServer()
    {
        var types = this.folder.CreateSubdirectory("types/bad");
        await File.WriteAllTextAsync(Path.Combine(types.FullName, "type.json"), """{ "name": "bad", "whoo": 1 }""");
        await File.WriteAllTextAsync(Path.Combine(types.FullName, "page.template"), "text x");
        await using var broken = new TestServer(("Database:Kind", "sqlite"), ("Database:File", Path.Combine(this.folder.FullName, "other.db")), ("Types:Folder", types.Parent!.FullName));
        broken.Invoking(b => b.CreateClient()).Should().Throw<InvalidOperationException>().WithMessage("*'bad'*");
    }

    [Fact]
    public async Task TheCommandLine_ManagesSystems()
    {
        var settings = this.server.Services.GetRequiredService<Settings>();
        async Task<(int Code, string Text)> Run(params string[] args)
        {
            using var output = new StringWriter();
            return (await Commands.RunAsync(args, settings, output), output.ToString());
        }

        var (code, text) = await Run("system", "add", "erp", "--types", "a, b", "--may-publish");
        code.Should().Be(0);
        (await this.server.Services.GetRequiredService<SystemStore>().FindAsync(text.Split('\n')[0].Trim()))!.Types.Should().Equal("a", "b");
        (await Run("system", "list")).Text.Should().Contain("erp  types: a, b  may publish");
        (await Run("system", "remove", "erp")).Code.Should().Be(0);
        (await Run("system", "remove", "erp")).Code.Should().Be(1);
        (await Run("system", "add", "--types")).Code.Should().Be(1);
        (await Run("types", "check", Path.Combine(AppContext.BaseDirectory, "types"))).Should().Match<(int Code, string Text)>(r => r.Code == 0 && r.Text.Contains("import-approval: fine"));
    }

    private TestServer Start() => new(("Database:Kind", "sqlite"), ("Database:File", Path.Combine(this.folder.FullName, "p.db")));
}
