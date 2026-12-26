// <copyright file="AuditLogContract.cs" company="GlutenFree">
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

/// <summary>
/// What every store with an audit log must do. Run against SQLite here and Postgres in the integration tests.
/// The tests may share a database, so each looks only at its own workflows.
/// </summary>
public abstract class AuditLogContract
{
    private static readonly ChangeContext Ann = new("ann", true, "ticket-7");
    private static readonly ChangeContext Bob = new("bob", false);

    protected abstract IPersistenceProvider Provider { get; }

    private IWorkflowRepository Workflows => this.Provider.Workflows;

    private IAuditLog Audit => this.Provider.Audit!;

    /// <summary>Runs SQL on the store, to set up what the repository can't.</summary>
    protected abstract Task ExecuteSqlAsync(string sql);

    [Fact]
    public async Task Every_workflow_change_is_recorded_and_the_rows_survive_a_purge()
    {
        var id = await this.Workflows.CreateAsync(Make("one"), Ann);
        await this.Workflows.UpdateAsync(id, Make("two"), Bob);
        await this.Workflows.DeleteAsync(id, Ann);
        await this.Workflows.RestoreAsync(id, Bob);
        await this.Workflows.PurgeAsync(id, Ann);

        var rows = await this.RowsAsync(id);

        rows.Select(r => (r.Action, r.Actor, r.ActorVerified, r.CorrelationId, r.WorkflowRevision, r.Details["name"])).Should().Equal(
            ("workflow.purge", "ann", true, "ticket-7", 2, "two"),
            ("workflow.restore", "bob", false, null, 2, "two"),
            ("workflow.delete", "ann", true, "ticket-7", 2, "two"),
            ("workflow.save", "bob", false, null, 2, "two"),
            ("workflow.create", "ann", true, "ticket-7", 1, "one"));
        rows.Should().OnlyContain(r => r.TargetType == "workflow" && r.TargetId == id);
        rows.Should().OnlyContain(r => r.At > DateTimeOffset.UtcNow.AddMinutes(-1) && r.At <= DateTimeOffset.UtcNow.AddSeconds(5));
        rows.Should().OnlyContain(r => r.Details.Keys.Order().SequenceEqual(new[] { "name", "version" }), "a purge must not leave definitions behind");
    }

    [Fact]
    public async Task A_change_nobody_is_named_for_is_still_recorded()
    {
        var id = await this.Workflows.CreateAsync(Make("one"));

        var row = (await this.RowsAsync(id)).Should().ContainSingle().Subject;
        (row.Actor, row.ActorVerified).Should().Be((null, false));
    }

    [Fact]
    public async Task What_did_not_happen_is_not_recorded()
    {
        var id = await this.Workflows.CreateAsync(Make("one"), Ann);
        await this.Workflows.UpdateAsync(id, Make("two"), Ann);
        var unknown = Guid.NewGuid();

        var stale = () => this.Workflows.UpdateAsync(id, Make("stale") with { Revision = 1 }, Bob);
        await stale.Should().ThrowAsync<WorkflowRevisionConflictException>();
        (await this.Workflows.RestoreAsync(id, Bob)).Should().BeFalse("it isn't deleted");
        (await this.Workflows.DeleteAsync(unknown, Bob)).Should().BeFalse();
        (await this.Workflows.PurgeAsync(unknown, Bob)).Should().BeFalse();

        (await this.RowsAsync(id)).Select(r => r.Action).Should().Equal("workflow.save", "workflow.create");
        (await this.RowsAsync(unknown)).Should().BeEmpty();
    }

    [Fact]
    public async Task If_the_audit_row_cannot_be_written_nothing_changes()
    {
        var active = await this.Workflows.CreateAsync(Make("active"), Ann);
        var deleted = await this.Workflows.CreateAsync(Make("deleted"), Ann);
        await this.Workflows.DeleteAsync(deleted, Ann);
        var created = Guid.NewGuid();

        await this.ExecuteSqlAsync("ALTER TABLE audit_log RENAME TO audit_log_away");
        try
        {
            var changes = new Func<Task>[]
            {
                () => this.Workflows.CreateAsync(Make("new") with { Id = created }, Ann),
                () => this.Workflows.UpdateAsync(active, Make("changed"), Ann),
                () => this.Workflows.DeleteAsync(active, Ann),
                () => this.Workflows.PurgeAsync(active, Ann),
                () => this.Workflows.RestoreAsync(deleted, Ann),
            };
            foreach (var change in changes)
            {
                await change.Should().ThrowAsync<Exception>();
            }
        }
        finally
        {
            await this.ExecuteSqlAsync("ALTER TABLE audit_log_away RENAME TO audit_log");
        }

        (await this.Workflows.GetByIdAsync(created, includeDeleted: true)).Should().BeNull();
        var kept = await this.Workflows.GetByIdAsync(active);
        (kept!.Name, kept.Revision).Should().Be(("active", 1));
        (await this.Workflows.ListRevisionsAsync(active, new Pagination(1, 10))).TotalCount.Should().Be(1);
        (await this.Workflows.ExistsAsync(deleted)).Should().BeFalse();
    }

    [Fact]
    public async Task Rows_can_be_filtered_and_paged()
    {
        var run = Guid.NewGuid();
        var actor = $"actor-{run:N}";
        for (var i = 1; i <= 3; i++)
        {
            await this.Audit.RecordAsync(new AuditEntry(new ChangeContext(actor, true, $"c{i}-{run:N}"), $"test.{i}", AuditTargets.Run, run, i));
        }

        var all = await this.Audit.ListAsync(new AuditFilter(Actor: actor), new Pagination(1, 2));
        all.TotalCount.Should().Be(3);
        all.Items.Select(r => r.Action).Should().Equal("test.3", "test.2");
        (await this.Audit.ListAsync(new AuditFilter(Actor: actor), new Pagination(2, 2))).Items.Select(r => r.Action).Should().Equal("test.1");
        all.Items[0].Details.Should().BeEmpty();

        var middle = all.Items[1];
        var filters = new[]
        {
            new AuditFilter(TargetId: run, Action: "test.2"),
            new AuditFilter(CorrelationId: $"c2-{run:N}"),
            new AuditFilter(Actor: actor, From: middle.At.ToOffset(TimeSpan.FromHours(5)), To: middle.At.ToOffset(TimeSpan.FromHours(-5))),
        };
        foreach (var filter in filters)
        {
            (await this.Audit.ListAsync(filter, new Pagination(1, 10))).Items.Should().Contain(r => r.Id == middle.Id);
        }

        (await this.Audit.ListAsync(filters[0], new Pagination(1, 10))).TotalCount.Should().Be(1);
        (await this.Audit.ListAsync(filters[1], new Pagination(1, 10))).TotalCount.Should().Be(1);
        (await this.Audit.ListAsync(new AuditFilter(Actor: actor, TargetType: "workflow"), new Pagination(1, 10))).TotalCount.Should().Be(0);
        (await this.Audit.ListAsync(new AuditFilter(Actor: actor, From: DateTimeOffset.UtcNow.AddHours(1)), new Pagination(1, 10))).TotalCount.Should().Be(0);
        (await this.Audit.ListAsync(new AuditFilter(Actor: actor, To: DateTimeOffset.UtcNow.AddHours(-1)), new Pagination(1, 10))).TotalCount.Should().Be(0);
    }

    private static WorkflowDefinition Make(string name) => new(
        Guid.Empty,
        name,
        "a description",
        new Version(1, 0, 0),
        Arr.create(new NodeDefinition("n1", "builtin.passthrough", "N1", HashMap<string, JsonElement>.Empty)),
        Arr<ConnectionDefinition>.Empty,
        HashMap<string, VariableDefinition>.Empty);

    private async Task<System.Collections.Generic.IReadOnlyList<AuditRecord>> RowsAsync(Guid target)
        => (await this.Audit.ListAsync(new AuditFilter(TargetId: target), new Pagination(1, 50))).Items;
}
