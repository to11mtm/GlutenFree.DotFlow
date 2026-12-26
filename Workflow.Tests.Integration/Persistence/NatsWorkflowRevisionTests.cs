// <copyright file="NatsWorkflowRevisionTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using FluentAssertions;
using LanguageExt;
using NATS.Client.KeyValueStore;
using Testcontainers.Nats;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Nats;
using Workflow.Persistence.Nats.Repositories;
using Workflow.Tests.Persistence;
using Xunit;

/// <summary>One NATS server for all tests of the class.</summary>
public sealed class NatsRevisionServer : IAsyncLifetime
{
    private readonly NatsContainer container = new NatsBuilder().WithImage("nats:2.10-alpine").WithCommand("-js").Build();

    public string Url => this.container.GetConnectionString();

    public Task InitializeAsync() => this.container.StartAsync();

    public Task DisposeAsync() => this.container.DisposeAsync().AsTask();
}

/// <summary>The contract against NATS, and what can go wrong there between two writes.</summary>
[Trait("Category", "Integration")]
public sealed class NatsWorkflowRevisionTests : WorkflowRevisionContract, IClassFixture<NatsRevisionServer>, IAsyncLifetime
{
    private readonly NatsPersistenceProvider provider;
    private readonly NatsConnectionManager raw;
    private INatsKVStore store = null!;

    public NatsWorkflowRevisionTests(NatsRevisionServer server)
    {
        this.provider = new NatsPersistenceProvider(server.Url);
        this.raw = new NatsConnectionManager(server.Url);
    }

    protected override IPersistenceProvider Provider => this.provider;

    private IWorkflowRepository Workflows => this.provider.Workflows;

    public async Task InitializeAsync()
    {
        await this.provider.InitializeAsync();
        this.store = await this.raw.KV.GetStoreAsync(NatsWorkflowRepository.BucketName);
    }

    public async Task DisposeAsync()
    {
        await this.provider.DisposeAsync();
        await this.raw.DisposeAsync();
    }

    /// <summary>Here a save writes the revision it replaces, so that is the key to take.</summary>
    protected override async Task BlockNextRevisionAsync(Guid id)
    {
        var doc = JsonNode.Parse((await this.store.GetEntryAsync<string>($"{id}")).Value!)!;
        var other = new JsonObject { ["definition"] = doc["definition"]!.DeepClone(), ["savedAt"] = "2020-01-01T00:00:00Z" };
        await this.store.CreateAsync($"{id}.rev.{doc["lineage"]}.1", other.ToJsonString());
    }

    [Fact]
    public async Task A_crash_between_the_two_writes_of_a_save_leaves_nothing_wrong()
    {
        var id = await this.Workflows.CreateAsync(Make("one"), new ChangeContext("ann", true));
        var crashing = this.With("TryUpdateAsync", () => throw new TimeoutException("crash"));
        var save = () => crashing.UpdateAsync(id, Make("lost"), new ChangeContext("bob", true));
        await save.Should().ThrowAsync<TimeoutException>();
        (await this.KeysAsync(id)).Should().HaveCount(2, "the crash was after the first write");

        var current = await this.Workflows.GetByIdAsync(id);
        (current!.Name, current.Revision).Should().Be(("one", 1));
        (await this.Workflows.GetRevisionAsync(id, 2)).Should().BeNull();
        (await this.Workflows.ListRevisionsAsync(id, new Pagination(1, 20))).Items.Select(r => (r.Revision, r.SavedBy)).Should().Equal((1, "ann"));

        // Deleting and restoring in between changes the document, but not the revision that was already copied.
        await this.Workflows.DeleteAsync(id);
        await this.Workflows.RestoreAsync(id);
        (await this.Workflows.UpdateAsync(id, Make("two") with { Revision = 1 }, new ChangeContext("cat", true))).Revision.Should().Be(2);
        (await this.Workflows.GetRevisionAsync(id, 1))!.Name.Should().Be("one");
        (await this.Workflows.ListRevisionsAsync(id, new Pagination(1, 20))).Items.Select(r => (r.Revision, r.SavedBy)).Should().Equal((2, "cat"), (1, "ann"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Delete_and_restore_do_not_undo_a_save_made_meanwhile(bool delete)
    {
        var id = await this.Workflows.CreateAsync(Make("one"));
        if (!delete)
        {
            await this.Workflows.DeleteAsync(id);
        }

        var racing = this.With("TryUpdateAsync", async () =>
        {
            if (!delete)
            {
                await this.Workflows.RestoreAsync(id);
            }

            await this.Workflows.UpdateAsync(id, Make("two"), null);
            if (!delete)
            {
                await this.Workflows.DeleteAsync(id);
            }
        });
        (await (delete ? racing.DeleteAsync(id) : racing.RestoreAsync(id))).Should().BeTrue();

        var current = await this.Workflows.GetByIdAsync(id, includeDeleted: true);
        (current!.Name, current.Revision).Should().Be(("two", 2));
        (await this.Workflows.ExistsAsync(id)).Should().Be(!delete);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_save_overtaken_by_a_purge_leaves_no_revision_behind(bool createdAgain)
    {
        var id = await this.Workflows.CreateAsync(Make("old"));
        var racing = this.With("TryCreateAsync", async () =>
        {
            await this.Workflows.PurgeAsync(id);
            if (createdAgain)
            {
                await this.Workflows.CreateAsync(Make("new") with { Id = id });
            }
        });
        var save = () => racing.UpdateAsync(id, Make("late"), null);

        if (!createdAgain)
        {
            await save.Should().ThrowAsync<InvalidOperationException>();
            (await this.KeysAsync(id)).Should().BeEmpty();
            return;
        }

        (await save()).Revision.Should().Be(2);
        (await this.Workflows.GetRevisionAsync(id, 1))!.Name.Should().Be("new", "the old workflow's revision 1 is not this one's");
        (await this.KeysAsync(id)).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_copy_left_by_a_save_that_crashed_after_a_purge_does_not_affect_a_new_workflow_with_that_id()
    {
        var id = await this.Workflows.CreateAsync(Make("old"));
        var racing = this.With("TryCreateAsync", () => this.Workflows.PurgeAsync(id), "TryUpdateAsync", () => throw new TimeoutException("crash"));
        var save = () => racing.UpdateAsync(id, Make("late"), null);
        await save.Should().ThrowAsync<TimeoutException>();
        (await this.KeysAsync(id)).Should().ContainSingle("the crash was before the save could remove its copy");

        await this.Workflows.CreateAsync(Make("new") with { Id = id });
        (await this.Workflows.UpdateAsync(id, Make("newer"), null)).Revision.Should().Be(2);
        (await this.Workflows.GetRevisionAsync(id, 1))!.Name.Should().Be("new");
        await this.Workflows.PurgeAsync(id);
        (await this.KeysAsync(id)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_interrupted_purge_shows_nothing_and_can_be_repeated()
    {
        var id = await this.Workflows.CreateAsync(Make("one"));
        await this.Workflows.UpdateAsync(id, Make("two"));
        var crashing = this.With("get_JetStreamContext", () => throw new TimeoutException("crash"));
        var purge = () => crashing.PurgeAsync(id);
        await purge.Should().ThrowAsync<TimeoutException>();
        (await this.KeysAsync(id)).Should().ContainSingle("the crash was before the revisions were removed");

        (await this.Workflows.GetRevisionAsync(id, 1)).Should().BeNull();
        (await this.Workflows.ListRevisionsAsync(id, new Pagination(1, 20))).TotalCount.Should().Be(0);
        (await this.Workflows.PurgeAsync(id)).Should().BeTrue();
        (await this.KeysAsync(id)).Should().BeEmpty();
        (await this.Workflows.PurgeAsync(id)).Should().BeFalse();
    }

    [Fact]
    public async Task Revisions_are_not_listed_or_found_as_workflows()
    {
        var tag = $"t{Guid.NewGuid():N}";
        var id = await this.Workflows.CreateAsync(Make($"{tag} one") with { Tags = Arr.create(tag) });
        await this.Workflows.UpdateAsync(id, Make($"{tag} two") with { Tags = Arr.create(tag) });
        await this.Workflows.UpdateAsync(id, Make($"{tag} three") with { Tags = Arr.create(tag) });
        (await this.KeysAsync(id)).Should().HaveCount(3);

        foreach (var filter in new[] { new WorkflowFilter(NameContains: tag), new WorkflowFilter(Tags: new[] { tag }) })
        {
            var page = await this.Workflows.GetAllAsync(filter, new Pagination(1, 20));
            page.TotalCount.Should().Be(1);
            (page.Items.Single().Name, page.Items.Single().Revision).Should().Be(($"{tag} three", 3));
        }

        (await this.Workflows.SearchAsync(tag)).Should().ContainSingle().Which.Revision.Should().Be(3);
    }

    [Fact]
    public async Task More_revisions_are_kept_than_KV_history_can_hold()
    {
        var id = await this.Workflows.CreateAsync(Make("v1"));
        for (var n = 2; n <= 70; n++)
        {
            (await this.Workflows.UpdateAsync(id, Make($"v{n}"), null)).Revision.Should().Be(n);
        }

        (await this.Workflows.GetRevisionAsync(id, 1))!.Name.Should().Be("v1");
        var last = await this.Workflows.ListRevisionsAsync(id, new Pagination(4, 20));
        (last.TotalCount, last.Items.Count, last.Items[0].Revision, last.Items[^1].Revision).Should().Be((70, 10, 10, 1));
        (await this.Workflows.ListRevisionsAsync(id, new Pagination(5, 20))).Items.Should().BeEmpty();
    }

    [Fact]
    public async Task A_document_from_before_revisions_is_revision_1()
    {
        var id = Guid.NewGuid();
        await this.store.PutAsync($"{id}", $$"""
            {"definition":{"id":"{{id}}","name":"old","version":"2.1","nodes":[],"connections":[],"variables":{} },
             "isActive":true,"createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-02-01T00:00:00Z"}
            """);

        var current = await this.Workflows.GetByIdAsync(id);
        (current!.Name, current.Revision).Should().Be(("old", 1));
        (await this.Workflows.GetRevisionAsync(id, 1))!.Name.Should().Be("old");

        await this.Workflows.DeleteAsync(id);
        await this.Workflows.RestoreAsync(id);
        (await this.Workflows.UpdateAsync(id, current with { Name = "new" }, new ChangeContext("ann", true))).Revision.Should().Be(2);
        (await this.Workflows.GetRevisionAsync(id, 1))!.Name.Should().Be("old");
        var first = (await this.Workflows.ListRevisionsAsync(id, new Pagination(1, 20))).Items[^1];
        (first.Revision, first.VersionLabel, first.SavedBy, first.SavedAt.Month).Should().Be((1, "2.1", null, 2));
    }

    [Fact]
    public async Task The_number_is_not_in_the_definition_and_create_replaces_nothing()
    {
        var id = await this.Workflows.CreateAsync(Make("one") with { Revision = 9 });
        await this.Workflows.UpdateAsync(id, Make("two") with { Revision = 1 });
        var again = () => this.Workflows.CreateAsync(Make("other") with { Id = id });
        await again.Should().ThrowAsync<InvalidOperationException>();

        foreach (var key in await this.KeysAsync(id))
        {
            var json = JsonNode.Parse((await this.store.GetEntryAsync<string>(key)).Value!)!;
            json["definition"]!["revision"].Should().BeNull();
        }

        (await this.Workflows.GetByIdAsync(id))!.Name.Should().Be("two");
    }

    private static WorkflowDefinition Make(string name) => new(
        Guid.Empty,
        name,
        null,
        new Version(1, 0, 0),
        Arr<NodeDefinition>.Empty,
        Arr<ConnectionDefinition>.Empty,
        HashMap<string, VariableDefinition>.Empty);

    /// <summary>A repository on the same bucket, where something happens before the first call of a store method.</summary>
    private IWorkflowRepository With(string method, Func<Task> before)
        => new NatsWorkflowRepository(Interrupt(this.store, method, before));

    private IWorkflowRepository With(string method, Func<Task> before, string method2, Func<Task> before2)
        => new NatsWorkflowRepository(Interrupt(Interrupt(this.store, method, before), method2, before2));

    private static INatsKVStore Interrupt(INatsKVStore inner, string method, Func<Task> before)
    {
        var proxy = DispatchProxy.Create<INatsKVStore, InterruptedStore>();
        var interrupted = (InterruptedStore)proxy;
        (interrupted.Inner, interrupted.Method, interrupted.Before) = (inner, method, before);
        return proxy;
    }

    private async Task<List<string>> KeysAsync(Guid id)
    {
        var keys = new List<string>();
        await foreach (var key in this.store.GetKeysAsync())
        {
            if (key.StartsWith($"{id}", StringComparison.Ordinal))
            {
                keys.Add(key);
            }
        }

        return keys;
    }

    public class InterruptedStore : DispatchProxy
    {
        public INatsKVStore Inner { get; set; } = null!;

        public string Method { get; set; } = string.Empty;

        public Func<Task>? Before { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == this.Method && this.Before is { } before)
            {
                this.Before = null;
                Task.Run(before).GetAwaiter().GetResult();
            }

            return targetMethod.Invoke(this.Inner, args);
        }
    }
}
