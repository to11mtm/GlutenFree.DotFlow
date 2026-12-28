// <copyright file="WholeWayTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests.Api;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Testcontainers.PostgreSql;
using static Processes.Tests.Api.Talk;

/// <summary>The two cases of milestone 1 from the first call to the decision, over HTTP.</summary>
public abstract class WholeWayTests : IAsyncLifetime
{
    private TestServer? server;

    private TestServer Server => this.server!;

    /// <inheritdoc/>
    public virtual async Task InitializeAsync() => this.server = new TestServer(await this.DatabaseAsync());

    /// <inheritdoc/>
    public virtual async Task DisposeAsync() => await this.Server.DisposeAsync();

    [Fact]
    public async Task AnImport_IsAskedFor_Seen_AndDecided()
    {
        var dotflow = await this.Server.SystemAsync();
        var anna = this.Server.Person("local:anna", Owners);

        var (status, asked) = await dotflow.Post("/api/v1/tasks", Import("run-1", askedBy: "local:sam", answerTo: Signal));
        status.Should().Be(201);
        asked.Text("status").Should().Be("open");
        var id = asked.Text("id");
        (await dotflow.Post("/api/v1/tasks", Import("run-1", askedBy: "local:sam", answerTo: Signal))).Status.Should().Be(200, "the same call again is the same task");

        (await anna.Get("/api/v1/me/inbox/count")).Body.GetProperty("count").GetInt32().Should().Be(1);
        (await anna.Get("/api/v1/me/inbox")).Body.Each("tasks", "title").Should().Equal("Load 4,212 changed rows");
        var (_, task) = await anna.Get($"/api/v1/me/tasks/{id}");
        task.Each("answers", "text").Should().Equal("Load 4,212 rows", "Refuse the file");
        task.Each("page", "kind").Should().Equal("figures", "note", "section", "text");
        task.TryGetProperty("whyNot", out _).Should().BeFalse();

        var (answered, after) = await anna.AnswerAsync(id, "approve", "Looks right");
        answered.Should().Be(200);
        after.Text("status").Should().Be("decided");
        after.GetProperty("answers").GetArrayLength().Should().Be(0);

        var (_, result) = await dotflow.Get($"/api/v1/tasks/{id}");
        (result.Text("outcome"), result.GetProperty("agreed").GetBoolean(), result.Text("content")).Should().Be(("approve", true, asked.Text("content")));
        result.Each("history", "what").Should().Equal("created", "opened", "answered", "decided");
        (await anna.Get("/api/v1/me/answered")).Body.Each("tasks", "id").Should().Equal(id);
        (await this.Server.Person("local:sam").Get("/api/v1/me/asked")).Body.Each("tasks", "id").Should().Equal(id);
    }

    [Fact]
    public async Task ARelease_NeedsTwoPeople_AndNeverWhoeverAsked()
    {
        var pipeline = await this.Server.SystemAsync("pipeline");
        var id = await pipeline.AskAsync(Release("build-18", askedBy: "local:sam"));
        var (sam, tom, priya) = (this.Server.Person("local:sam", Approvers), this.Server.Person("local:tom", Approvers), this.Server.Person("local:priya", Approvers));

        var (_, seen) = await sam.Get($"/api/v1/me/tasks/{id}");
        seen.GetProperty("answers").GetArrayLength().Should().Be(0);
        seen.Text("whyNot").Should().Contain("You asked for this yourself");
        var (refused, why) = await sam.AnswerAsync(id, "approve");
        (refused, why.Text("code")).Should().Be((403, "isTheAsker"));

        var (_, once) = await tom.AnswerAsync(id, "approve");
        (once.Text("status"), once.GetProperty("agreed").GetInt32(), once.GetProperty("need").GetInt32()).Should().Be(("open", 1, 2));
        (await tom.AnswerAsync(id, "approve")).Status.Should().Be(200, "the same answer again changes nothing");
        (await tom.AnswerAsync(id, "reject", "no")).Body.Text("code").Should().Be("alreadyAnswered");
        (await priya.AnswerAsync(id, "approve")).Body.Text("status").Should().Be("decided");
    }

    [Fact]
    public async Task ANewerFile_TakesThePlaceOfAnOlderOne()
    {
        var dotflow = await this.Server.SystemAsync();
        var anna = this.Server.Person("local:anna", Owners);
        var old = await dotflow.AskAsync(Import("a", subject: "prices", order: 7));
        var (_, before) = await anna.Get($"/api/v1/me/tasks/{old}");
        var newer = await dotflow.AskAsync(Import("b", rows: 5000, subject: "prices", order: 8));

        (await dotflow.Get($"/api/v1/tasks/{old}")).Body.Text("status").Should().Be("replaced");
        var (status, late) = await anna.Post($"/api/v1/me/tasks/{old}/answer", new { outcome = "approve", content = before.Text("content") });
        (status, late.Text("detail")).Should().Be((409, "A newer one took its place."));
        (await anna.Get("/api/v1/me/inbox")).Body.Each("tasks", "id").Should().Equal(newer);
        (await dotflow.Post("/api/v1/tasks", Import("c", subject: "prices", order: 6))).Body.Text("status").Should().Be("replaced", "it comes too late");
    }

    /// <summary>Makes a database.</summary>
    /// <returns>The settings for it.</returns>
    protected abstract Task<(string Name, string Value)[]> DatabaseAsync();
}

/// <summary>On SQLite.</summary>
public sealed class SqliteWholeWayTests : WholeWayTests
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("processes-");

    /// <inheritdoc/>
    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        this.folder.Delete(recursive: true);
    }

    /// <inheritdoc/>
    protected override Task<(string Name, string Value)[]> DatabaseAsync() => Task.FromResult<(string, string)[]>([("Database:Kind", "sqlite"), ("Database:File", Path.Combine(this.folder.FullName, "p.db"))]);
}

/// <summary>On Postgres. Needs Docker.</summary>
[Trait("Category", "Docker")]
public sealed class PostgresWholeWayTests : WholeWayTests
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:16-alpine").Build();

    /// <inheritdoc/>
    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await this.container.DisposeAsync();
    }

    /// <inheritdoc/>
    protected override async Task<(string Name, string Value)[]> DatabaseAsync()
    {
        await this.container.StartAsync();
        return [("Database:Kind", "postgres"), ("Database:ConnectionString", this.container.GetConnectionString())];
    }
}
