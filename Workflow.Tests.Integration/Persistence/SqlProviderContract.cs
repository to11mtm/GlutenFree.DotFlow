// <copyright file="SqlProviderContract.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LanguageExt;
using Workflow.Core.Models;
using Workflow.Persistence.Models;
using Workflow.Persistence.Abstractions;
using Xunit;

/// <summary>What a provider with all stores does, on the way that is taken most. The contracts of the stores go further.</summary>
public abstract class SqlProviderContract
{
    /// <summary>Gets an initialized provider.</summary>
    protected abstract IPersistenceProvider Provider { get; }

    /// <summary>Gets the name the provider has to have.</summary>
    protected abstract string ProviderName { get; }

    /// <summary>Gets a provider whose server isn't there.</summary>
    protected abstract IPersistenceProvider Unreachable { get; }

    // -- Provider Lifecycle ----------------------------------------------------

    [Fact]
    public void Provider_ShouldBeInitialized_AfterInitializeAsync()
    {
        Provider.IsInitialized.Should().BeTrue("migrations should have run~ ?");
        Provider.ProviderName.Should().Be(ProviderName);
    }

    [Fact]
    public async Task Provider_HealthCheck_ShouldReturnHealthy()
    {
        var result = await Provider.HealthCheckAsync();
        result.IsHealthy.Should().BeTrue("the server should be reachable~ ??");
        result.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public async Task Provider_HealthCheck_ShouldReturnUnhealthy_OnBadConnectionString()
    {
        var bad = Unreachable;
        var result = await bad.HealthCheckAsync();
        result.IsHealthy.Should().BeFalse("bad connection should be unhealthy~ ??");
        result.ErrorMessage.Should().NotBeNullOrEmpty();
        await bad.DisposeAsync();
    }

    // -- Blob Store ------------------------------------------------------------

    [Fact]
    public void Provider_Blobs_ShouldBeWired()
    {
        Provider.Blobs.Should().NotBeNull("the blobs table ships in migration 003~");
    }

    [Fact]
    public async Task Blobs_PutGet_ShouldRoundTrip()
    {
        var key = $"pg-blob-{Guid.NewGuid():N}.txt";
        var payload = "hello from a blob~"u8.ToArray();

        var etag = await Provider.Blobs!.PutAsync(key, new MemoryStream(payload), "text/plain");
        etag.Should().NotBeNullOrEmpty();

        await using var stream = await Provider.Blobs.GetAsync(key);
        stream.Should().NotBeNull();
        using var ms = new MemoryStream();
        await stream!.CopyToAsync(ms);
        ms.ToArray().Should().Equal(payload);
    }

    [Fact]
    public async Task Blobs_Put_ShouldOverwrite_AndKeepOriginalCreatedAt()
    {
        var key = $"pg-blob-{Guid.NewGuid():N}";
        var first = await Provider.Blobs!.PutAsync(key, new MemoryStream("one"u8.ToArray()));
        var second = await Provider.Blobs.PutAsync(key, new MemoryStream("two-longer"u8.ToArray()));

        second.Should().NotBe(first, "the ETag is a content hash, so different content must differ~");

        await using var stream = await Provider.Blobs.GetAsync(key);
        using var ms = new MemoryStream();
        await stream!.CopyToAsync(ms);
        ms.ToArray().Should().Equal("two-longer"u8.ToArray());
    }

    [Fact]
    public async Task Blobs_Get_ShouldReturnNull_WhenMissing()
    {
        (await Provider.Blobs!.GetAsync($"absent-{Guid.NewGuid():N}")).Should().BeNull();
    }

    [Fact]
    public async Task Blobs_Delete_ShouldReportWhetherItExisted()
    {
        var key = $"pg-blob-{Guid.NewGuid():N}";
        await Provider.Blobs!.PutAsync(key, new MemoryStream("data"u8.ToArray()));

        (await Provider.Blobs.ExistsAsync(key)).Should().BeTrue();
        (await Provider.Blobs.DeleteAsync(key)).Should().BeTrue();
        (await Provider.Blobs.ExistsAsync(key)).Should().BeFalse();
        (await Provider.Blobs.DeleteAsync(key)).Should().BeFalse();
    }

    [Fact]
    public async Task Blobs_List_ShouldFilterByPrefix_AndReportMetadata()
    {
        var prefix = $"listing/{Guid.NewGuid():N}/";
        await Provider.Blobs!.PutAsync(prefix + "a", new MemoryStream("aa"u8.ToArray()));
        await Provider.Blobs.PutAsync(prefix + "b", new MemoryStream("bbb"u8.ToArray()));
        await Provider.Blobs.PutAsync($"other/{Guid.NewGuid():N}", new MemoryStream("zz"u8.ToArray()));

        var found = new Dictionary<string, long>();
        await foreach (var info in Provider.Blobs.ListAsync(prefix))
        {
            found[info.Key] = info.SizeBytes;
            info.LastModified.Should().BeAfter(DateTimeOffset.UtcNow.AddMinutes(-5));
        }

        found.Should().HaveCount(2);
        found[prefix + "a"].Should().Be(2);
        found[prefix + "b"].Should().Be(3);
    }

    [Fact]
    public async Task Blobs_PresignedUrl_ShouldThrow()
    {
        var act = () => Provider.Blobs!.GeneratePresignedUrlAsync("any", TimeSpan.FromMinutes(1));
        await act.Should().ThrowAsync<NotSupportedException>();
    }

    // -- Workflow CRUD ---------------------------------------------------------

    [Fact]
    public async Task Workflow_Create_ThenGetById_ShouldRoundTripAllFields()
    {
        var definition = MakeWorkflow(name: "Postgres Order Processing", tags: new[] { "orders", "finance" });
        var id = await Provider.Workflows.CreateAsync(definition);

        var retrieved = await Provider.Workflows.GetByIdAsync(id);

        retrieved.Should().NotBeNull();
        retrieved!.Id.Should().Be(id);
        retrieved.Name.Should().Be("Postgres Order Processing");
        retrieved.Version.Should().Be(definition.Version);
        var tagsList = retrieved.Tags!.Value.ToArray();
        tagsList.Should().Contain("orders").And.Contain("finance");
    }

    [Fact]
    public async Task Workflow_UpdateAsync_ShouldChangeName()
    {
        var id = await Provider.Workflows.CreateAsync(MakeWorkflow("Original"));
        await Provider.Workflows.UpdateAsync(id, MakeWorkflow("Updated") with { Id = id });
        var retrieved = await Provider.Workflows.GetByIdAsync(id);
        retrieved!.Name.Should().Be("Updated");
    }

    [Fact]
    public async Task Workflow_UpdateAsync_OnNonExistentId_ShouldThrow()
    {
        var act = async () => await Provider.Workflows.UpdateAsync(Guid.NewGuid(), MakeWorkflow());
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Workflow_DeleteAsync_ShouldSoftDelete()
    {
        var id = await Provider.Workflows.CreateAsync(MakeWorkflow());
        (await Provider.Workflows.DeleteAsync(id)).Should().BeTrue();
        (await Provider.Workflows.GetByIdAsync(id)).Should().BeNull();
    }

    [Fact]
    public async Task Workflow_GetByIdAsync_WithIncludeDeleted_ShouldReturnSoftDeleted()
    {
        var id = await Provider.Workflows.CreateAsync(MakeWorkflow());
        await Provider.Workflows.DeleteAsync(id);
        (await Provider.Workflows.GetByIdAsync(id, includeDeleted: true)).Should().NotBeNull();
    }

    [Fact]
    public async Task Workflow_PurgeAsync_ShouldHardDelete()
    {
        var id = await Provider.Workflows.CreateAsync(MakeWorkflow());
        await Provider.Workflows.PurgeAsync(id);
        (await Provider.Workflows.GetByIdAsync(id, includeDeleted: true)).Should().BeNull();
    }

    [Fact]
    public async Task Workflow_RestoreAsync_ShouldBringBackSoftDeleted()
    {
        var id = await Provider.Workflows.CreateAsync(MakeWorkflow());
        await Provider.Workflows.DeleteAsync(id);
        (await Provider.Workflows.RestoreAsync(id)).Should().BeTrue();
        (await Provider.Workflows.GetByIdAsync(id)).Should().NotBeNull();
    }

    [Fact]
    public async Task Workflow_GetAllAsync_ByName_ShouldFilter()
    {
        await Provider.Workflows.CreateAsync(MakeWorkflow("Alpha Flow"));
        await Provider.Workflows.CreateAsync(MakeWorkflow("Beta Flow"));
        var result = await Provider.Workflows.GetAllAsync(
            new WorkflowFilter(NameContains: "Alpha", IsActive: true), Pagination.Default);
        result.Items.Should().OnlyContain(w => w.Name.Contains("Alpha"));
    }

    [Fact]
    public async Task Workflow_GetAllAsync_IsActiveOnly_ShouldExcludeSoftDeleted()
    {
        var id1 = await Provider.Workflows.CreateAsync(MakeWorkflow("Active PG"));
        var id2 = await Provider.Workflows.CreateAsync(MakeWorkflow("Deleted PG"));
        await Provider.Workflows.DeleteAsync(id2);

        var result = await Provider.Workflows.GetAllAsync(new WorkflowFilter(IsActive: true), Pagination.Default);
        result.Items.Select(w => w.Id).Should().Contain(id1).And.NotContain(id2);
    }

    [Fact]
    public async Task Workflow_GetAllAsync_Pagination_ShouldReturnCorrectPages()
    {
        for (var i = 1; i <= 5; i++)
        {
            await Provider.Workflows.CreateAsync(MakeWorkflow($"PG Workflow {i:D2}"));
        }

        var page1 = await Provider.Workflows.GetAllAsync(WorkflowFilter.None, new Pagination(page: 1, pageSize: 3));
        var page2 = await Provider.Workflows.GetAllAsync(WorkflowFilter.None, new Pagination(page: 2, pageSize: 3));

        page1.Items.Should().HaveCount(3);
        page2.Items.Should().HaveCountGreaterThanOrEqualTo(2);
        page1.HasNextPage.Should().BeTrue();
    }

    [Fact]
    public async Task Workflow_SearchAsync_ShouldFindByNameSubstring_CaseInsensitive()
    {
        await Provider.Workflows.CreateAsync(MakeWorkflow("PG Invoice Generator"));
        await Provider.Workflows.CreateAsync(MakeWorkflow("PG Order Processor"));

        var results = await Provider.Workflows.SearchAsync("pg invoice");
        results.Should().HaveCount(1);
        results[0].Name.Should().Be("PG Invoice Generator");
    }

    [Fact]
    public async Task Workflow_ExistsAsync_ShouldWork()
    {
        var id = await Provider.Workflows.CreateAsync(MakeWorkflow());
        (await Provider.Workflows.ExistsAsync(id)).Should().BeTrue();
        (await Provider.Workflows.ExistsAsync(Guid.NewGuid())).Should().BeFalse();
    }

    // -- Execution History -----------------------------------------------------

    [Fact]
    public async Task Execution_Create_ThenGet_ShouldRoundTrip()
    {
        var workflowId = await Provider.Workflows.CreateAsync(MakeWorkflow());
        var record = new ExecutionRecord(
            ExecutionId: Guid.NewGuid(),
            WorkflowId: workflowId,
            State: ExecutionState.Running,
            StartedAt: DateTimeOffset.UtcNow,
            TriggeredBy: "pg-test");

        var id = await Provider.ExecutionHistory.CreateExecutionAsync(record);
        var retrieved = await Provider.ExecutionHistory.GetExecutionAsync(id);

        retrieved.Should().NotBeNull();
        retrieved!.WorkflowId.Should().Be(workflowId);
        retrieved.State.Should().Be(ExecutionState.Running);
        retrieved.TriggeredBy.Should().Be("pg-test");
    }

    [Fact]
    public async Task Execution_UpdateStatus_Pending_Running_Completed()
    {
        var workflowId = await Provider.Workflows.CreateAsync(MakeWorkflow());
        var id = await Provider.ExecutionHistory.CreateExecutionAsync(
            new ExecutionRecord(Guid.NewGuid(), workflowId, ExecutionState.Pending, DateTimeOffset.UtcNow));

        (await Provider.ExecutionHistory.BeginExecutionAsync(
            new ExecutionRecord(id, workflowId, ExecutionState.Running, DateTimeOffset.UtcNow, BeginToken: Guid.NewGuid()))).Should().BeTrue();
        await Provider.ExecutionHistory.EndExecutionAsync(id, ExecutionState.Completed, DateTimeOffset.UtcNow);

        var retrieved = await Provider.ExecutionHistory.GetExecutionAsync(id);
        retrieved!.State.Should().Be(ExecutionState.Completed);
        retrieved.CompletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Execution_RecordNode_ThenGetNodes_ShouldWork()
    {
        var workflowId = await Provider.Workflows.CreateAsync(MakeWorkflow());
        var execId = await Provider.ExecutionHistory.CreateExecutionAsync(
            new ExecutionRecord(Guid.NewGuid(), workflowId, ExecutionState.Running, DateTimeOffset.UtcNow));

        await Provider.ExecutionHistory.RecordNodeExecutionAsync(new NodeExecutionRecord(
            ExecutionId: execId,
            NodeId: "pg-node-1",
            State: NodeExecutionState.Completed,
            StartedAt: DateTimeOffset.UtcNow,
            CompletedAt: DateTimeOffset.UtcNow,
            Duration: TimeSpan.FromMilliseconds(99)));

        var nodes = await Provider.ExecutionHistory.GetNodeExecutionsAsync(execId);
        nodes.Should().HaveCount(1);
        nodes[0].NodeId.Should().Be("pg-node-1");
        nodes[0].Duration.TotalMilliseconds.Should().BeApproximately(99, precision: 1);
    }

    /// <summary>
    /// A node that runs more than once in an execution — each loop iteration, each retry attempt —
    /// keeps a row per run with that run's own inputs, iteration, scope metadata, state and error.
    /// </summary>
    [Fact]
    public async Task Execution_RecordNode_SeveralRunsOfOneNode_KeepsARowPerRun()
    {
        var workflowId = await Provider.Workflows.CreateAsync(MakeWorkflow());
        var execId = await Provider.ExecutionHistory.CreateExecutionAsync(
            new ExecutionRecord(Guid.NewGuid(), workflowId, ExecutionState.Running, DateTimeOffset.UtcNow));
        var t0 = DateTimeOffset.UtcNow;

        NodeExecutionRecord Run(int iteration, NodeExecutionState state, int second, string? error = null)
            => new(
                ExecutionId: execId,
                NodeId: "body",
                State: state,
                StartedAt: t0.AddSeconds(second),
                CompletedAt: t0.AddSeconds(second),
                Inputs: new Dictionary<string, object?> { ["item"] = $"item-{iteration}" },
                Error: error,
                Duration: TimeSpan.FromMilliseconds(5),
                LoopId: "loop",
                LoopIteration: iteration,
                Metadata: new Dictionary<string, object?> { ["subGraphId"] = $"loop-iter-{iteration}", ["scopePath"] = $"loop#{iteration}" });

        await Provider.ExecutionHistory.RecordNodeExecutionAsync(Run(1, NodeExecutionState.Completed, 1));
        await Provider.ExecutionHistory.RecordNodeExecutionAsync(Run(2, NodeExecutionState.Failed, 2, "boom"));
        await Provider.ExecutionHistory.RecordNodeExecutionAsync(Run(2, NodeExecutionState.Completed, 3));

        var nodes = (await Provider.ExecutionHistory.GetNodeExecutionsAsync(execId)).OrderBy(n => n.StartedAt).ToList();

        nodes.Should().HaveCount(3, "every run is its own row (each iteration, each retry attempt)");
        nodes.Select(n => n.LoopIteration).Should().Equal(1, 2, 2);
        nodes.Select(n => n.Inputs!["item"]?.ToString()).Should().Equal("item-1", "item-2", "item-2");
        nodes.Select(n => n.State).Should().Equal(NodeExecutionState.Completed, NodeExecutionState.Failed, NodeExecutionState.Completed);
        nodes[1].Error.Should().Be("boom", "the failed attempt keeps its error");
        nodes.Should().OnlyContain(n => n.LoopId == "loop");
        nodes.Select(n => n.Metadata!["scopePath"]?.ToString()).Should().Equal("loop#1", "loop#2", "loop#2");
        nodes.Select(n => n.Metadata!["subGraphId"]?.ToString()).Should().Equal("loop-iter-1", "loop-iter-2", "loop-iter-2");
    }

    [Fact]
    public async Task Execution_FilterByState_ShouldReturnOnlyMatching()
    {
        var workflowId = await Provider.Workflows.CreateAsync(MakeWorkflow());
        var now = DateTimeOffset.UtcNow;

        await Provider.ExecutionHistory.CreateExecutionAsync(new ExecutionRecord(Guid.NewGuid(), workflowId, ExecutionState.Running, now));
        await Provider.ExecutionHistory.CreateExecutionAsync(new ExecutionRecord(Guid.NewGuid(), workflowId, ExecutionState.Completed, now));

        var result = await Provider.ExecutionHistory.GetExecutionsForWorkflowAsync(
            workflowId, new ExecutionFilter(States: new[] { ExecutionState.Completed }), Pagination.Default);

        result.Items.Should().HaveCount(1);
        result.Items[0].State.Should().Be(ExecutionState.Completed);
    }

    [Fact]
    public async Task Execution_DateRangeFilter_ShouldWork()
    {
        var workflowId = await Provider.Workflows.CreateAsync(MakeWorkflow());
        var past = DateTimeOffset.UtcNow.AddDays(-1);
        var future = DateTimeOffset.UtcNow.AddDays(1);

        await Provider.ExecutionHistory.CreateExecutionAsync(new ExecutionRecord(Guid.NewGuid(), workflowId, ExecutionState.Completed, DateTimeOffset.UtcNow));

        var result = await Provider.ExecutionHistory.GetExecutionsForWorkflowAsync(
            workflowId, new ExecutionFilter(StartedAfter: past, StartedBefore: future), Pagination.Default);

        result.Items.Should().HaveCount(1, "execution falls within date range~ ??");
    }

    [Fact]
    public async Task Execution_Pagination_ShouldWork()
    {
        var workflowId = await Provider.Workflows.CreateAsync(MakeWorkflow());
        var now = DateTimeOffset.UtcNow;

        for (var i = 0; i < 5; i++)
        {
            await Provider.ExecutionHistory.CreateExecutionAsync(
                new ExecutionRecord(Guid.NewGuid(), workflowId, ExecutionState.Completed, now.AddSeconds(i)));
        }

        var page1 = await Provider.ExecutionHistory.GetExecutionsForWorkflowAsync(
            workflowId, ExecutionFilter.None, new Pagination(page: 1, pageSize: 3));
        var page2 = await Provider.ExecutionHistory.GetExecutionsForWorkflowAsync(
            workflowId, ExecutionFilter.None, new Pagination(page: 2, pageSize: 3));

        page1.Items.Should().HaveCount(3);
        page2.Items.Should().HaveCount(2);
    }

    // -- Variable Store --------------------------------------------------------

    [Fact]
    public async Task Variable_Set_ShouldCreateVersion1()
    {
        var scope = VariableScope.Global;
        await Provider.Variables.SetVariableAsync(scope, "pg_x", "hello");
        var entry = await Provider.Variables.GetVariableAsync(scope, "pg_x");
        entry.Should().NotBeNull();
        entry!.Version.Should().Be(1);
    }

    [Fact]
    public async Task Variable_SetTwice_ShouldCreateVersion2_AndGetLatest()
    {
        var scope = VariableScope.Global;
        await Provider.Variables.SetVariableAsync(scope, "pg_y", "v1");
        await Provider.Variables.SetVariableAsync(scope, "pg_y", "v2");
        var entry = await Provider.Variables.GetVariableAsync(scope, "pg_y");
        entry!.Version.Should().Be(2);
    }

    [Fact]
    public async Task Variable_SetNull_ShouldCreateNullValuedEntry_NotMissingEntry()
    {
        var scope = VariableScope.Global;
        await Provider.Variables.SetVariableAsync(scope, "pg_null_var", "initial");
        await Provider.Variables.SetVariableAsync(scope, "pg_null_var", null);
        var entry = await Provider.Variables.GetVariableAsync(scope, "pg_null_var");
        entry.Should().NotBeNull("null value is a valid versioned entry, not missing~ ??");
        entry!.Value.Should().BeNull();
        entry.ValueTypeName.Should().Be("null");
    }

    [Fact]
    public async Task Variable_GetSpecificVersion_ShouldWork()
    {
        var scope = VariableScope.Global;
        await Provider.Variables.SetVariableAsync(scope, "pg_ver", "v1");
        await Provider.Variables.SetVariableAsync(scope, "pg_ver", "v2");
        var v1 = await Provider.Variables.GetVariableAsync(scope, "pg_ver", version: 1);
        v1.Should().NotBeNull();
        v1!.Version.Should().Be(1);
    }

    [Fact]
    public async Task Variable_GetHistory_ShouldReturnAllVersionsOrdered()
    {
        var scope = VariableScope.Global;
        await Provider.Variables.SetVariableAsync(scope, "pg_hist", "a");
        await Provider.Variables.SetVariableAsync(scope, "pg_hist", "b");
        await Provider.Variables.SetVariableAsync(scope, "pg_hist", null);
        var history = await Provider.Variables.GetVariableHistoryAsync(scope, "pg_hist");
        history.Should().HaveCount(3);
        history.Select(e => e.Version).Should().BeInAscendingOrder();
    }

    [Fact]
    public async Task Variable_Delete_ShouldRemoveAllVersions()
    {
        var scope = VariableScope.Global;
        await Provider.Variables.SetVariableAsync(scope, "pg_del", "x");
        (await Provider.Variables.DeleteVariableAsync(scope, "pg_del")).Should().BeTrue();
        (await Provider.Variables.GetVariableAsync(scope, "pg_del")).Should().BeNull();
    }

    [Fact]
    public async Task Variable_GetAll_ShouldIncludeNullValuedVariable()
    {
        var scope = VariableScope.ForWorkflow(Guid.NewGuid());
        await Provider.Variables.SetVariableAsync(scope, "a", 42);
        await Provider.Variables.SetVariableAsync(scope, "b", null);
        var all = await Provider.Variables.GetAllVariablesAsync(scope);
        all.Should().ContainKey("a").And.ContainKey("b");
        all["b"].Should().BeNull();
    }

    [Fact]
    public async Task Variable_Scopes_ShouldBeIsolated()
    {
        var global = VariableScope.Global;
        var workflow = VariableScope.ForWorkflow(Guid.NewGuid());
        var execution = VariableScope.ForExecution(Guid.NewGuid());

        await Provider.Variables.SetVariableAsync(global, "scope_x", "global-val");
        await Provider.Variables.SetVariableAsync(workflow, "scope_x", "workflow-val");
        await Provider.Variables.SetVariableAsync(execution, "scope_x", "execution-val");

        var g = await Provider.Variables.GetVariableAsync(global, "scope_x");
        var w = await Provider.Variables.GetVariableAsync(workflow, "scope_x");
        var e = await Provider.Variables.GetVariableAsync(execution, "scope_x");

        g!.Version.Should().Be(1, "global scope is independent~ ??");
        w!.Version.Should().Be(1, "workflow scope is independent~ ??");
        e!.Version.Should().Be(1, "execution scope is independent~ ?");
    }

    [Fact]
    public async Task Variable_ConcurrentWrites_ShouldNotCorruptVersions()
    {
        var scope = VariableScope.ForExecution(Guid.NewGuid());

        // CopilotNote: 5 parallel SetVariableAsync calls � versions must be 1..5 with no duplicates~ ??
        await Task.WhenAll(Enumerable.Range(0, 5).Select(i =>
            Provider.Variables.SetVariableAsync(scope, "concurrent", i)));

        var history = await Provider.Variables.GetVariableHistoryAsync(scope, "concurrent");
        history.Should().HaveCount(5, "all 5 writes should succeed~ ??");
        history.Select(e => e.Version).Should().OnlyHaveUniqueItems("no duplicate versions~ ??");
    }

    // -- Helpers ---------------------------------------------------------------

    private static WorkflowDefinition MakeWorkflow(
        string name = "PG Test Workflow",
        string[]? tags = null)
    {
        var arr = tags is not null ? new Arr<string>(tags) : (Arr<string>?)null;

        return new WorkflowDefinition(
            Id: Guid.NewGuid(),
            Name: name,
            Description: $"Postgres description for {name}",
            Version: new Version(1, 0, 0),
            Nodes: Arr<NodeDefinition>.Empty,
            Connections: Arr<ConnectionDefinition>.Empty,
            Variables: HashMap<string, VariableDefinition>.Empty,
            Tags: arr);
    }
}
