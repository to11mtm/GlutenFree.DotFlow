// <copyright file="WorkflowRevisionContract.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using LanguageExt;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Xunit;

/// <summary>What every store that keeps workflow revisions must do. Run against SQLite here, and Postgres and NATS in the integration tests.</summary>
public abstract class WorkflowRevisionContract
{
    protected abstract IPersistenceProvider Provider { get; }

    private IWorkflowRepository Workflows => this.Provider.Workflows;

    /// <summary>Runs SQL on the store, to set up what the repository can't.</summary>
    protected virtual Task ExecuteSqlAsync(string sql) => throw new NotSupportedException("This store has no SQL.");

    /// <summary>
    /// Takes the place of the record that the next save of a workflow at revision 1 has to write, so that this write,
    /// and nothing else, fails.
    /// </summary>
    protected virtual Task BlockNextRevisionAsync(Guid id) => this.ExecuteSqlAsync($"""
        INSERT INTO workflow_revisions (workflow_id, revision, definition, version_label, saved_at)
        SELECT workflow_id, 2, definition, version_label, saved_at FROM workflow_revisions WHERE CAST(workflow_id AS TEXT) = '{id}'
        """);

    private static WorkflowDefinition Make(string name) => new(
        Guid.Empty,
        name,
        null,
        new Version(1, 0, 0),
        Arr.create(new NodeDefinition("n1", "builtin.passthrough", "N1", HashMap<string, JsonElement>.Empty)),
        Arr<ConnectionDefinition>.Empty,
        HashMap<string, VariableDefinition>.Empty);

    [Fact]
    public async Task Pages_of_workflows_with_a_tag_are_full_and_count_only_those()
    {
        var tag = $"t{Guid.NewGuid():N}";
        foreach (var other in new[] { tag + "x", "x" + tag, tag.ToUpperInvariant(), "another", "another" })
        {
            await this.Workflows.CreateAsync(Make($"{tag} without") with { Tags = Arr.create(other) });
        }

        await this.Workflows.CreateAsync(Make($"{tag} without"));
        foreach (var tags in new[] { new[] { tag }, new[] { "first", tag }, new[] { "first", tag, "last" } })
        {
            await this.Workflows.CreateAsync(Make($"{tag} {tags.Length}") with { Tags = new Arr<string>(tags) });
        }

        async Task<(int Total, string Names)> Find(int page, params string[] tags)
        {
            var found = await this.Workflows.GetAllAsync(new WorkflowFilter(Tags: tags), new Pagination(page, 2));
            return (found.TotalCount, string.Join(',', found.Items.Select(w => w.Name[^1])));
        }

        (await Find(1, tag)).Should().Be((3, "1,2"));
        (await Find(2, tag)).Should().Be((3, "3"));
        (await Find(1, tag, "first")).Should().Be((2, "2,3"));
        (await Find(1, tag, "last")).Should().Be((1, "3"));
        (await Find(1, tag, "missing")).Should().Be((0, string.Empty));
    }

    [Fact]
    public async Task Many_who_read_at_the_same_time_each_get_their_workflow_as_last_saved()
    {
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
        {
            var id = await this.Workflows.CreateAsync(Make($"{i} at 1"));
            for (var revision = 2; revision <= 6; revision++)
            {
                await this.Workflows.UpdateAsync(id, Make($"{i} at {revision}"), null);
                var read = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => this.Workflows.GetByIdAsync(id)));
                read.Select(w => $"{w!.Id} {w.Name} {w.Revision}").Should().OnlyContain(w => w == $"{id} {i} at {revision} {revision}");
            }

            await this.Workflows.DeleteAsync(id, null);
            (await this.Workflows.GetByIdAsync(id)).Should().BeNull();
            (await this.Workflows.GetByIdAsync(id, includeDeleted: true))!.Id.Should().Be(id);
            (await this.Workflows.GetByIdAsync(Guid.NewGuid())).Should().BeNull();
        }))).WaitAsync(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task Every_save_is_kept()
    {
        this.Workflows.SupportsRevisions.Should().BeTrue();
        var id = await this.Workflows.CreateAsync(Make("one") with { Revision = 99 }, new ChangeContext("ann", true));
        (await this.Workflows.GetByIdAsync(id))!.Revision.Should().Be(1, "the store assigns revisions, not the client");

        var second = await this.Workflows.UpdateAsync(id, Make("two") with { Revision = 1 }, new ChangeContext("bob", true));
        var third = await this.Workflows.UpdateAsync(id, Make("three"), null);

        (second.Revision, second.Name, third.Revision).Should().Be((2, "two", 3));
        var current = await this.Workflows.GetByIdAsync(id);
        (current!.Name, current.Revision).Should().Be(("three", 3));
        var names = new[] { "one", "two", "three" };
        for (var n = 1; n <= 3; n++)
        {
            var kept = await this.Workflows.GetRevisionAsync(id, n);
            (kept!.Id, kept.Name, kept.Revision, kept.Nodes.Count).Should().Be((id, names[n - 1], n, 1));
        }

        (await this.Workflows.GetRevisionAsync(id, 4)).Should().BeNull();
        (await this.Workflows.GetRevisionAsync(Guid.NewGuid(), 1)).Should().BeNull();

        var list = await this.Workflows.ListRevisionsAsync(id, new Pagination(1, 2));
        list.TotalCount.Should().Be(3);
        list.Items.Select(r => (r.Revision, r.SavedBy, r.VersionLabel)).Should().Equal((3, null, "1.0.0"), (2, "bob", "1.0.0"));
        list.Items[0].SavedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Of_parallel_saves_from_one_revision_one_goes_through()
    {
        var id = await this.Workflows.CreateAsync(Make("base"));

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            try
            {
                return (await this.Workflows.UpdateAsync(id, Make($"writer-{i}") with { Revision = 1 }, new ChangeContext($"{i}", true))).Name;
            }
            catch (WorkflowRevisionConflictException ex)
            {
                (ex.Expected, ex.Current).Should().Be((1, 2));
                return null;
            }
        })));

        var winner = results.Single(r => r is not null);
        (await this.Workflows.GetByIdAsync(id))!.Name.Should().Be(winner);
        (await this.Workflows.GetRevisionAsync(id, 2))!.Name.Should().Be(winner);
        (await this.Workflows.ListRevisionsAsync(id, new Pagination(1, 20))).TotalCount.Should().Be(2);
    }

    [Fact]
    public async Task Parallel_saves_without_a_revision_all_go_through_and_none_is_lost()
    {
        var id = await this.Workflows.CreateAsync(Make("base"));

        var saved = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(i => Task.Run(() => this.Workflows.UpdateAsync(id, Make($"writer-{i}"), null))));

        saved.Select(s => s.Revision!.Value).Should().BeEquivalentTo(Enumerable.Range(2, 8));
        foreach (var save in saved)
        {
            (await this.Workflows.GetRevisionAsync(id, save.Revision!.Value))!.Name.Should().Be(save.Name);
        }
    }

    [Fact]
    public async Task If_the_revision_cannot_be_stored_the_workflow_stays_unchanged()
    {
        var id = await this.Workflows.CreateAsync(Make("before"));
        await this.BlockNextRevisionAsync(id);

        var save = () => this.Workflows.UpdateAsync(id, Make("after"), null);
        await save.Should().ThrowAsync<Exception>();

        var current = await this.Workflows.GetByIdAsync(id);
        (current!.Name, current.Revision).Should().Be(("before", 1));
    }

    [Fact]
    public async Task Delete_keeps_the_revisions_and_purge_removes_them()
    {
        var id = await this.Workflows.CreateAsync(Make("one"));
        var other = await this.Workflows.CreateAsync(Make("other"));
        await this.Workflows.UpdateAsync(id, Make("two"));

        await this.Workflows.DeleteAsync(id);
        (await this.Workflows.GetRevisionAsync(id, 1))!.Name.Should().Be("one");
        var save = () => this.Workflows.UpdateAsync(id, Make("three"), null);
        await save.Should().ThrowAsync<InvalidOperationException>();

        await this.Workflows.PurgeAsync(id);
        (await this.Workflows.GetRevisionAsync(id, 1)).Should().BeNull();
        (await this.Workflows.ListRevisionsAsync(id, new Pagination(1, 20))).TotalCount.Should().Be(0);
        (await this.Workflows.GetRevisionAsync(other, 1)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_run_record_keeps_its_revision()
    {
        var id = await this.Workflows.CreateAsync(Make("one"));
        var history = this.Provider.ExecutionHistory;
        var now = DateTimeOffset.UtcNow;
        var known = await history.CreateExecutionAsync(new ExecutionRecord(Guid.NewGuid(), id, ExecutionState.Running, now, WorkflowRevision: 7));
        var unknown = await history.CreateExecutionAsync(new ExecutionRecord(Guid.NewGuid(), id, ExecutionState.Running, now));

        (await history.GetExecutionAsync(known))!.WorkflowRevision.Should().Be(7);
        (await history.GetExecutionAsync(unknown))!.WorkflowRevision.Should().BeNull();
    }
}
