// <copyright file="InMemoryExecutionHistory.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>
/// The one in-memory history for tests. It passes the same contract as the real stores
/// (<see cref="ExecutionRecordContract"/>), and remembers what was asked of it.
/// </summary>
public class InMemoryExecutionHistory : IExecutionHistoryRepository
{
    private readonly object sync = new();
    private readonly Dictionary<Guid, ExecutionRecord> runs = new();
    private readonly List<NodeExecutionRecord> nodes;

    /// <summary>Initializes a new instance of the <see cref="InMemoryExecutionHistory"/> class.</summary>
    /// <param name="nodes">Where node records go; lock it to read it while a run is going.</param>
    public InMemoryExecutionHistory(List<NodeExecutionRecord>? nodes = null) => this.nodes = nodes ?? new List<NodeExecutionRecord>();

    /// <summary>Gets the records as passed to begin, whatever came of it.</summary>
    public ConcurrentQueue<ExecutionRecord> Begins { get; } = new();

    /// <summary>Gets the ends as asked for, whatever came of it.</summary>
    public ConcurrentQueue<(Guid Id, ExecutionState State, string? Error)> Ends { get; } = new();

    /// <summary>Gets or sets how long it takes to write a node record.</summary>
    public TimeSpan NodeRecordDelay { get; set; }

    /// <summary>Gets the node records so far.</summary>
    public IReadOnlyList<NodeExecutionRecord> Nodes
    {
        get
        {
            lock (this.nodes)
            {
                return this.nodes.ToList();
            }
        }
    }

    /// <summary>Gets or sets a run's record.</summary>
    /// <param name="id">The run.</param>
    public ExecutionRecord? this[Guid id]
    {
        get
        {
            lock (this.sync)
            {
                return this.runs.GetValueOrDefault(id);
            }
        }

        set
        {
            lock (this.sync)
            {
                this.runs[id] = value!;
            }
        }
    }

    public Task<Guid> CreateExecutionAsync(ExecutionRecord record, CancellationToken ct = default)
    {
        var id = record.ExecutionId == Guid.Empty ? Guid.NewGuid() : record.ExecutionId;
        lock (this.sync)
        {
            this.runs.Add(id, record with { ExecutionId = id });
        }

        return Task.FromResult(id);
    }

    public bool SupportsRequestKeys => true;

    public Task<ExecutionRecord?> FindByRequestKeyAsync(string caller, string key, CancellationToken ct = default)
    {
        lock (this.sync)
        {
            return Task.FromResult(this.Find(caller, key));
        }
    }

    public virtual Task<bool> AcceptExecutionAsync(ExecutionRecord record, CancellationToken ct = default)
    {
        lock (this.sync)
        {
            if (record.Request?.Key is { } key && this.Find(key.Caller, key.Key) is not null)
            {
                return Task.FromResult(false);
            }

            return Task.FromResult(this.runs.TryAdd(record.ExecutionId, record with { State = ExecutionState.Pending, Inputs = null, BeginToken = null }));
        }
    }

    public virtual Task<bool> BeginExecutionAsync(ExecutionRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record.BeginToken);
        this.Begins.Enqueue(record);
        lock (this.sync)
        {
            if (this.runs.TryGetValue(record.ExecutionId, out var known)
                && known.State != ExecutionState.Pending
                && !(known.State == ExecutionState.Running && known.BeginToken == record.BeginToken))
            {
                return Task.FromResult(false);
            }

            this.runs[record.ExecutionId] = record with { State = ExecutionState.Running, TriggeredBy = record.TriggeredBy ?? known?.TriggeredBy, Request = known?.Request ?? record.Request };
            return Task.FromResult(true);
        }
    }

    public virtual Task<EndExecutionResult> EndExecutionAsync(
        Guid executionId,
        ExecutionState state,
        DateTimeOffset endTime,
        string? error = null,
        ExecutionState? onlyFrom = null,
        IReadOnlyDictionary<string, object?>? outputs = null,
        CancellationToken ct = default)
    {
        ExecutionStates.RequireTerminal(state);
        this.Ends.Enqueue((executionId, state, error));
        lock (this.sync)
        {
            if (!this.runs.TryGetValue(executionId, out var known))
            {
                return Task.FromResult(EndExecutionResult.Missing);
            }

            if (known.State.IsTerminal() || (onlyFrom is { } required && known.State != required))
            {
                return Task.FromResult(EndExecutionResult.Unchanged);
            }

            this.runs[executionId] = known with { State = state, CompletedAt = endTime, Error = error, Outputs = outputs };
            return Task.FromResult(EndExecutionResult.Ended);
        }
    }

    public Task<IReadOnlyList<ExecutionRecord>> GetExecutionsInStateAsync(ExecutionState state, DateTimeOffset startedBefore, int limit, CancellationToken ct = default)
    {
        lock (this.sync)
        {
            return Task.FromResult<IReadOnlyList<ExecutionRecord>>(
                this.runs.Values.Where(r => r.State == state && r.StartedAt < startedBefore).OrderBy(r => r.StartedAt).Take(limit)
                    .Select(r => r with { Inputs = null, Outputs = null }).ToList());
        }
    }

    public virtual Task<ExecutionRecord?> GetExecutionAsync(Guid executionId, CancellationToken ct = default) => Task.FromResult(this[executionId]);

    public Task<PagedResult<ExecutionRecord>> FindExecutionsAsync(Guid? workflowId, ExecutionFilter filter, Pagination pagination, CancellationToken ct = default)
    {
        lock (this.sync)
        {
            var all = this.runs.Values
                .Where(r => (workflowId is null || r.WorkflowId == workflowId)
                    && (filter.CorrelationId is null || r.Request?.CorrelationId == filter.CorrelationId)
                    && (filter.States is not { Length: > 0 } || filter.States.Contains(r.State)))
                .OrderByDescending(r => r.StartedAt)
                .ToList();
            return Task.FromResult(new PagedResult<ExecutionRecord>(
                all.Skip(pagination.Skip).Take(pagination.PageSize).Select(r => r with { Inputs = null, Outputs = null }).ToList(), all.Count, pagination.Page, pagination.PageSize));
        }
    }

    public async Task RecordNodeExecutionAsync(NodeExecutionRecord nodeRecord, CancellationToken ct = default)
    {
        if (this.NodeRecordDelay > TimeSpan.Zero)
        {
            await Task.Delay(this.NodeRecordDelay, ct);
        }

        lock (this.nodes)
        {
            this.nodes.Add(nodeRecord);
        }
    }

    public Task<IReadOnlyList<NodeExecutionRecord>> GetNodeExecutionsAsync(Guid executionId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<NodeExecutionRecord>>(this.Nodes.Where(n => n.ExecutionId == executionId).ToList());

    private ExecutionRecord? Find(string caller, string key)
        => this.runs.Values.SingleOrDefault(r => r.Request?.Key is { } known && known.Caller == caller && known.Key == key);
}
