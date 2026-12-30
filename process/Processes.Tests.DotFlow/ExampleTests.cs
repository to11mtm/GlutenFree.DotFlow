// <copyright file="ExampleTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests.DotFlow;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Processes.Core;

/// <summary>The workflows in <c>process/examples/dotflow</c>, exactly as somebody new gets them.</summary>
public sealed class ExampleTests : WholeWay
{
    [Fact]
    public async Task APriceImport_AsksOnlyWhenALotChanges_AndGoesOnWithTheAnswer()
    {
        await this.PrepareAsync();
        var (run, task) = await this.AskAsync("price-import.json", 1);
        task.Task.Type.Should().Be("import-approval");
        await this.DecideAsync(task.Id, "local:anna", "data-owners", "approve");
        await this.UntilAsync(run, "Completed");
        (await this.RanAsync(run)).Should().Contain("load").And.NotContain("stop");

        // Refused, and a newer one that takes the place of an older one.
        var (second, old) = await this.AskAsync("price-import.json", 2);
        var (third, current) = await this.AskAsync("price-import.json", 3);
        await this.UntilAsync(second, "Completed");
        (await this.RanAsync(second)).Should().Contain("stop").And.NotContain("load");
        (await this.Tasks.ReadAsync(old.Id))!.Task.Status.Should().Be(Core.TaskStatus.Replaced);
        await this.DecideAsync(current.Id, "local:anna", "data-owners", "reject");
        await this.UntilAsync(third, "Completed");
        (await this.RanAsync(third)).Should().Contain("stop").And.NotContain("load");

        var few = await this.RunAsync((await File.ReadAllTextAsync(Example("price-import.json"))).Replace("const rows = 4212;", "const rows = 12;", StringComparison.Ordinal));
        await this.UntilAsync(few, "Completed");
        (await this.RanAsync(few)).Should().BeEquivalentTo("read", "load");
    }

    [Fact]
    public async Task ARelease_NeedsTwo_WhoDidntAskForIt()
    {
        await this.PrepareAsync();
        var (run, task) = await this.AskAsync("release.json", 1);
        var asker = await this.Tasks.ChangeAsync(task.Id, t => TaskDecisions.Answer(t, Who("local:sam", "release-approvers"), "approve", null, DateTimeOffset.UtcNow), DateTimeOffset.UtcNow);
        asker.Refused!.Kind.Should().Be(RefusalKind.IsTheAsker);
        await this.DecideAsync(task.Id, "local:tom", "release-approvers", "approve");
        await Task.Delay(500);
        (await this.GetAsync($"/api/v1/executions/{run}/detail")).GetProperty("state").GetString().Should().Be("Waiting", "one isn't enough");
        await this.DecideAsync(task.Id, "local:priya", "release-approvers", "approve");
        await this.UntilAsync(run, "Completed");
        (await this.RanAsync(run)).Should().Contain("live").And.NotContain("stop");
    }

    private static string Example(string name) => Path.Combine(ServerProgram.Top.FullName, "process", "examples", "dotflow", name);

    private static Actor Who(string person, string group) => new(new Seat(new PersonRef("local", person[6..]), [new GroupRef("local", group)]), []);

    // What process/compose.yaml sets up.
    private async Task PrepareAsync()
    {
        await this.SendAsync(HttpMethod.Put, "/api/v1/variables/approvalsUrl?scope=Global", new { value = this.Processes.Url });
        await this.SendAsync(HttpMethod.Put, "/api/v1/variables/approvalsKey?scope=Global", new { value = this.Key, secretMode = "Secret" });
    }

    private async Task<Guid> RunAsync(string workflow)
    {
        var created = await this.PostAsync("/api/v1/workflows", JsonElement.Parse(workflow));
        return (await this.PostAsync($"/api/v1/workflows/{created.GetProperty("id").GetGuid()}/execute", new { })).GetProperty("executionId").GetGuid();
    }

    private async Task<(Guid Run, Processes.Store.StoredTask Task)> AskAsync(string example, int count)
    {
        var run = await this.RunAsync(await File.ReadAllTextAsync(Example(example)));
        await this.UntilAsync(run, "Waiting");
        var asked = (await this.Tasks.AskedByAsync(new PersonRef("local", "sam"))).Lines;
        asked.Should().HaveCount(count);
        return (run, (await this.Tasks.ReadAsync(asked.MaxBy(t => t.CreatedAt)!.Id))!);
    }

    private async Task DecideAsync(Guid task, string person, string group, string outcome)
        => (await this.Tasks.ChangeAsync(task, t => TaskDecisions.Answer(t, Who(person, group), outcome, "Because", DateTimeOffset.UtcNow), DateTimeOffset.UtcNow)).Refused.Should().BeNull();

    private async Task<List<string>> RanAsync(Guid run)
        => [.. (await this.GetAsync($"/api/v1/executions/{run}/nodes")).EnumerateArray().Where(n => n.GetProperty("state").GetString() == "Completed").Select(n => n.GetProperty("nodeId").GetString()!)];
}
