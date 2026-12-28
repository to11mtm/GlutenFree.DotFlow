// <copyright file="SqlServerExecutionHistoryRepository.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

using LinqToDB.Async;

namespace Workflow.Persistence.SqlServer.Repositories;

using System.Text.Json;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.DataProvider.SqlServer;
using Microsoft.Data.SqlClient;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.SqlServer.Data;
using Workflow.Persistence.SqlServer.Data.Entities;

/// <summary>
/// 📊 SQL Server-backed implementation of <see cref="IExecutionHistoryRepository"/>~ ✨💖
/// </summary>
public sealed class SqlServerExecutionHistoryRepository : IExecutionHistoryRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // Measured with 128 runs at once: 4 save the most, 8 and 16 get in each other's way. (Postgres is best with 8.)
    private static readonly WriteQueueLimits NodeWrites = new(Writers: 4);

    // Everything but the inputs and outputs, which can be megabytes for each run.
    private static readonly System.Linq.Expressions.Expression<Func<ExecutionEntity, ExecutionEntity>> WithoutValues = e => new ExecutionEntity
    {
        Id = e.Id,
        WorkflowId = e.WorkflowId,
        State = e.State,
        StartedAt = e.StartedAt,
        CompletedAt = e.CompletedAt,
        Error = e.Error,
        TriggeredBy = e.TriggeredBy,
        WorkflowRevision = e.WorkflowRevision,
        BeginToken = e.BeginToken,
        RequestCaller = e.RequestCaller,
        RequestKey = e.RequestKey,
        RequestSalt = e.RequestSalt,
        RequestHash = e.RequestHash,
        CorrelationId = e.CorrelationId,
        OnBehalfOf = e.OnBehalfOf,
        CallbackEndpoint = e.CallbackEndpoint,
    };

    private readonly WorkflowDataConnectionFactory _factory;
    private readonly WriteQueue<ExecutionNodeEntity> _nodeWrites;
    private readonly SharedReads<Guid, ExecutionEntity, ExecutionRecord?> _summaryReads;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqlServerExecutionHistoryRepository"/> class~ 🔌.
    /// </summary>
    /// <param name="factory">The data connection factory.</param>
    public SqlServerExecutionHistoryRepository(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _nodeWrites = new WriteQueue<ExecutionNodeEntity>(SaveNodesAsync, SizeOf, NodeWrites);
        _summaryReads = new SharedReads<Guid, ExecutionEntity, ExecutionRecord?>(ReadSummariesAsync, entity => entity is null ? null : MapToRecord(entity));
    }

    /// <inheritdoc/>
    public bool SupportsRequestKeys => true;

    /// <inheritdoc/>
    public async Task<Guid> CreateExecutionAsync(ExecutionRecord record, CancellationToken ct = default)
    {
        var id = record.ExecutionId == Guid.Empty ? Guid.NewGuid() : record.ExecutionId;
        return await _factory.RunAsync(
            async db =>
            {
                await db.InsertAsync(ToEntity(id, record), token: ct).ConfigureAwait(false);
                return id;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task<bool> AcceptExecutionAsync(ExecutionRecord record, CancellationToken ct = default)
        => TryInsertAsync(record with { State = ExecutionState.Pending, Inputs = null, BeginToken = null }, ct);

    /// <inheritdoc/>
    public async Task<ExecutionRecord?> FindByRequestKeyAsync(string caller, string key, CancellationToken ct = default)
    {
        return await _factory.RunAsync(
            async db =>
            {
                var entity = await db.Executions
                    .FirstOrDefaultAsync(e => e.RequestCaller == caller && e.RequestKey == key, token: ct)
                    .ConfigureAwait(false);
                return entity is null ? null : MapToRecord(entity);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> BeginExecutionAsync(ExecutionRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record.BeginToken);
        var entity = ToEntity(record.ExecutionId, record with { State = ExecutionState.Running });
        var pending = nameof(ExecutionState.Pending);
        var running = nameof(ExecutionState.Running);

        // The same token: this executor's own begin went through and only the answer was lost.
        var updated = await _factory.RunAsync(
            db => db.Executions
                .Where(e => e.Id == entity.Id && (e.State == pending || (e.State == running && e.BeginToken == entity.BeginToken)))
                .Set(e => e.State, running)
                .Set(e => e.StartedAt, entity.StartedAt)
                .Set(e => e.Inputs, entity.Inputs)
                .Set(e => e.TriggeredBy, e => entity.TriggeredBy ?? e.TriggeredBy)
                .Set(e => e.WorkflowRevision, entity.WorkflowRevision)
                .Set(e => e.BeginToken, entity.BeginToken)
                .UpdateAsync(token: ct),
            ct).ConfigureAwait(false);
        if (updated == 1)
        {
            return true;
        }

        return await TryInsertAsync(record with { State = ExecutionState.Running }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<EndExecutionResult> EndExecutionAsync(
        Guid executionId,
        ExecutionState state,
        DateTimeOffset endTime,
        string? error = null,
        ExecutionState? onlyFrom = null,
        IReadOnlyDictionary<string, object?>? outputs = null,
        CancellationToken ct = default)
    {
        ExecutionStates.RequireTerminal(state);
        var savedOutputs = outputs is null ? null : JsonSerializer.Serialize(outputs, JsonOptions);
        var id = executionId;
        var completedAt = endTime;
        return await _factory.RunAsync(
            async db =>
            {
                await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
                var ended = await db.Executions
                    .Where(e => e.Id == id)
                    .Where(Unfinished(onlyFrom))
                    .Set(e => e.State, state.ToString())
                    .Set(e => e.CompletedAt, completedAt)
                    .Set(e => e.Error, error)
                    .Set(e => e.Outputs, savedOutputs)
                    .UpdateWithOutputAsync((_, e) => new
                    {
                        e.WorkflowId,
                        e.WorkflowRevision,
                        e.StartedAt,
                        e.CompletedAt,
                        e.Error,
                        e.CorrelationId,
                        e.CallbackEndpoint,
                    })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                if (ended.Count == 1)
                {
                    // Nothing waits any more. A parked run executes nowhere, so nobody else would remove its ownership row.
                    await db.RunWaits.Where(w => w.ExecutionId == id).DeleteAsync(token: ct).ConfigureAwait(false);
                    await db.ExecutionOwners.Where(o => o.ExecutionId == id && o.Owner == IRunWaitStore.ParkedOwner).DeleteAsync(token: ct).ConfigureAwait(false);

                    // Whoever ends a run, and there are several, the notice is there if and only if the end is.
                    var run = ended[0];
                    if (run.CallbackEndpoint is not null)
                    {
                        var record = new ExecutionRecord(
                            executionId,
                            run.WorkflowId,
                            state,
                            run.StartedAt,
                            run.CompletedAt,
                            Outputs: outputs,
                            Error: run.Error,
                            WorkflowRevision: run.WorkflowRevision,
                            Request: new RunRequest(run.CorrelationId));
                        var notice = CompletionNotice.For(record, run.CallbackEndpoint);
                        await db.InsertAsync(CompletionNoticeEntity.From(notice), token: ct).ConfigureAwait(false);
                    }

                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    return EndExecutionResult.Ended;
                }

                return await db.Executions.AnyAsync(e => e.Id == id, token: ct).ConfigureAwait(false)
                    ? EndExecutionResult.Unchanged
                    : EndExecutionResult.Missing;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ExecutionRecord>> GetExecutionsInStateAsync(
        ExecutionState state,
        DateTimeOffset startedBefore,
        int limit,
        CancellationToken ct = default)
    {
        var name = state.ToString();
        var before = startedBefore;
        return await _factory.RunAsync(
            async db =>
            {
                var items = await db.Executions
                    .Where(e => e.State == name && e.StartedAt < before)
                    .OrderBy(e => e.StartedAt)
                    .Take(limit)
                    .Select(WithoutValues)
                    .ToListAsync(token: ct)
                    .ConfigureAwait(false);
                return items.Select(MapToRecord).ToList();
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<ExecutionRecord?> GetExecutionAsync(Guid executionId, CancellationToken ct = default)
    {
        return await _factory.RunAsync(
            async db =>
            {
                var entity = await db.Executions
                    .FirstOrDefaultAsync(e => e.Id == executionId, token: ct)
                    .ConfigureAwait(false);

                return entity is null ? null : MapToRecord(entity);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>Live views ask for each run that starts, so those that ask at the same time are read together.</remarks>
    public Task<ExecutionRecord?> GetExecutionSummaryAsync(Guid executionId, CancellationToken ct = default) => _summaryReads.ReadAsync(executionId, ct);

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<Guid, ExecutionRecord>> GetExecutionSummariesAsync(IReadOnlyCollection<Guid> executionIds, CancellationToken ct = default)
    {
        // One query for any number: the ids are a single parameter.
        var wanted = JsonSerializer.Serialize(executionIds);
        var runs = await _factory.RunAsync(
            db => db.Executions
                .AsSqlServer()
                .WithForceSeek()
                .Where(e => SqlServerFunctions.IsOneOf(e.Id, wanted))
                .Select(WithoutValues)
                .ToListAsync(token: ct),
            ct).ConfigureAwait(false);
        return runs.ToDictionary(e => e.Id, MapToRecord);
    }

    /// <inheritdoc/>
    public async Task<PagedResult<ExecutionRecord>> FindExecutionsAsync(
        Guid? workflowId,
        ExecutionFilter filter,
        Pagination pagination,
        CancellationToken ct = default)
    {
        return await _factory.RunAsync(
            async db =>
            {
                var query = db.Executions.AsQueryable();
                if (workflowId is { } id)
                {
                    var workflow = id;
                    query = query.Where(e => e.WorkflowId == workflow);
                }

                if (filter.CorrelationId is { } correlationId)
                {
                    query = query.Where(e => e.CorrelationId == correlationId);
                }

                if (filter.States is { Length: > 0 })
                {
                    IReadOnlyList<string> stateNames = filter.States.Select(s => s.ToString()).ToArray();
                    query = query.Where(e => stateNames.Contains(e.State));
                }

                if (filter.StartedAfter.HasValue)
                {
                    var after = filter.StartedAfter.Value;
                    query = query.Where(e => e.StartedAt >= after);
                }

                if (filter.StartedBefore.HasValue)
                {
                    var before = filter.StartedBefore.Value;
                    query = query.Where(e => e.StartedAt <= before);
                }

                var totalCount = await query.CountAsync(token: ct).ConfigureAwait(false);
                var items = await query
                    .OrderByDescending(e => e.StartedAt)
                    .ThenBy(e => e.Id)
                    .Skip(pagination.Skip)
                    .Take(pagination.PageSize)
                    .Select(WithoutValues)
                    .ToListAsync(token: ct)
                    .ConfigureAwait(false);

                return new PagedResult<ExecutionRecord>(
                    items.Select(MapToRecord).ToList(),
                    totalCount,
                    pagination.Page,
                    pagination.PageSize);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task RecordNodeExecutionAsync(NodeExecutionRecord nodeRecord, CancellationToken ct = default)
    {
        // Every record is its own row: one per loop iteration / branch and per retry attempt (this
        // used to upsert on (execution, node), so later runs overwrote earlier ones)~
        return _nodeWrites.WriteAsync(
            new ExecutionNodeEntity
            {
                ExecutionId = nodeRecord.ExecutionId,
                NodeId = nodeRecord.NodeId,
                State = nodeRecord.State.ToString(),
                StartedAt = nodeRecord.StartedAt,
                CompletedAt = nodeRecord.CompletedAt,
                Inputs = nodeRecord.Inputs is not null ? JsonSerializer.Serialize(nodeRecord.Inputs, JsonOptions) : null,
                Outputs = nodeRecord.Outputs is not null ? JsonSerializer.Serialize(nodeRecord.Outputs, JsonOptions) : null,
                Error = nodeRecord.Error,
                DurationMs = nodeRecord.Duration == default ? null : (long)nodeRecord.Duration.TotalMilliseconds,
                LoopId = nodeRecord.LoopId,
                LoopIteration = nodeRecord.LoopIteration,
                SubGraphId = nodeRecord.Metadata?.TryGetValue("subGraphId", out var subGraphId) == true ? subGraphId?.ToString() : null,
                Metadata = nodeRecord.Metadata is { Count: > 0 } ? JsonSerializer.Serialize(nodeRecord.Metadata, JsonOptions) : null,
            },
            ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<NodeExecutionRecord>> GetNodeExecutionsAsync(
        Guid executionId,
        CancellationToken ct = default)
    {
        return await _factory.RunAsync(
            async db =>
            {
                var items = await db.ExecutionNodes
                    .Where(n => n.ExecutionId == executionId)
                    .OrderBy(n => n.StartedAt)
                    .ThenBy(n => n.Id)
                    .ToListAsync(token: ct)
                    .ConfigureAwait(false);

                return items.Select(MapToNodeRecord).ToList();
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<NodeState>> GetNodeStatesAsync(Guid executionId, CancellationToken ct = default)
    {
        var nodes = await _factory.RunAsync(
            db => db.ExecutionNodes
                .Where(n => n.ExecutionId == executionId)
                .OrderBy(n => n.StartedAt)
                .ThenBy(n => n.Id)
                .Select(n => new { n.NodeId, n.State, n.StartedAt, n.CompletedAt })
                .ToListAsync(token: ct),
            ct).ConfigureAwait(false);
        return nodes
            .Select(n => new NodeState(n.NodeId, Enum.Parse<NodeExecutionState>(n.State), n.StartedAt, n.CompletedAt))
            .ToList();
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static ExecutionEntity ToEntity(Guid id, ExecutionRecord record) =>
        new ExecutionEntity
    {
        Id = id,
        WorkflowId = record.WorkflowId,
        State = record.State.ToString(),
        StartedAt = record.StartedAt,
        CompletedAt = record.CompletedAt,
        Inputs = record.Inputs is not null ? JsonSerializer.Serialize(record.Inputs, JsonOptions) : null,
        Outputs = record.Outputs is not null ? JsonSerializer.Serialize(record.Outputs, JsonOptions) : null,
        Error = record.Error,
        TriggeredBy = record.TriggeredBy,
        WorkflowRevision = record.WorkflowRevision,
        BeginToken = record.BeginToken,
        RequestCaller = record.Request?.Key?.Caller,
        RequestKey = record.Request?.Key?.Key,
        RequestSalt = record.Request?.Key?.Salt,
        RequestHash = record.Request?.Key?.Hash,
        CorrelationId = record.Request?.CorrelationId,
        OnBehalfOf = record.Request?.OnBehalfOf,
        CallbackEndpoint = record.Request?.Callback,
    };

    private static System.Linq.Expressions.Expression<Func<ExecutionEntity, bool>> Unfinished(ExecutionState? onlyFrom)
    {
        if (onlyFrom is { } state)
        {
            var name = state.ToString();
            return e => e.State == name;
        }

        return e => e.State != nameof(ExecutionState.Completed)
            && e.State != nameof(ExecutionState.Failed)
            && e.State != nameof(ExecutionState.Cancelled);
    }

    private static RunRequest? ToRequest(ExecutionEntity entity)
    {
        var key = entity.RequestKey is null
            ? null
            : new RequestKey(entity.RequestCaller!, entity.RequestKey, entity.RequestSalt!, entity.RequestHash!);
        return key is null && entity.CorrelationId is null && entity.OnBehalfOf is null && entity.CallbackEndpoint is null
            ? null
            : new RunRequest(entity.CorrelationId, entity.OnBehalfOf, key, entity.CallbackEndpoint);
    }

    private Task<IReadOnlyDictionary<Guid, ExecutionEntity>> ReadSummariesAsync(IReadOnlyList<Guid> ids, bool wait)
    {
        var wanted = JsonSerializer.Serialize(ids);
        return _factory.RunAsync<IReadOnlyDictionary<Guid, ExecutionEntity>>(
            async db =>
            {
                // Looked up by the key: a scan of a small table would meet the locks of all others.
                var runs = db.Executions.AsSqlServer().WithForceSeek();
                runs = wait ? runs : runs.WithNoWait();
                return (await runs
                    .Where(e => SqlServerFunctions.IsOneOf(e.Id, wanted))
                    .Select(WithoutValues)
                    .ToListAsync()
                    .ConfigureAwait(false)).ToDictionary(e => e.Id);
            },
            CancellationToken.None);
    }

    private static long SizeOf(ExecutionNodeEntity node)
        => (node.Inputs?.Length ?? 0L) + (node.Outputs?.Length ?? 0L) + (node.Metadata?.Length ?? 0L) + (node.Error?.Length ?? 0L);

    // Whether an error is about the values: not a timeout, a deadlock or a lock timeout, nor (above 16) a server in trouble.
    private static bool IsAboutValues(SqlException ex) => ex.Class is >= 11 and <= 16 && ex.Number is not (-2 or 1205 or 1222);

    // All or none, as the queue wants it.
    private Task SaveNodesAsync(IReadOnlyList<ExecutionNodeEntity> nodes) => _factory.RunAsync(
        async db =>
        {
            if (nodes.Count == 1)
            {
                await db.InsertAsync(nodes[0]).ConfigureAwait(false);
                return;
            }

            await using var tx = await db.BeginTransactionAsync().ConfigureAwait(false);
            try
            {
                await db.BulkCopyAsync(new BulkCopyOptions { BulkCopyType = BulkCopyType.MultipleRows, UseParameters = true }, nodes).ConfigureAwait(false);
            }
            catch (SqlException ex) when (IsAboutValues(ex))
            {
                // Before the commit, so nothing is saved.
                throw new BatchRefusedException(ex);
            }

            await tx.CommitAsync().ConfigureAwait(false);
        },
        CancellationToken.None);

    // Inserts the run unless there already is one with this id or request key. Any other failure is thrown.
    private async Task<bool> TryInsertAsync(ExecutionRecord record, CancellationToken ct)
    {
        try
        {
            await CreateExecutionAsync(record, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Most likely the id is taken, which is an answer and not a failure. Ask, rather than read driver error codes.
            if (await GetExecutionAsync(record.ExecutionId, ct).ConfigureAwait(false) is not { } existing)
            {
                if (record.Request?.Key is { } key && await FindByRequestKeyAsync(key.Caller, key.Key, ct).ConfigureAwait(false) is not null)
                {
                    return false;
                }

                throw;
            }

            // Ours after all: the insert went through and only the answer was lost.
            return record.BeginToken is not null && existing.BeginToken == record.BeginToken;
        }
    }

    private static ExecutionRecord MapToRecord(ExecutionEntity e) =>
        new ExecutionRecord(
            ExecutionId: e.Id,
            WorkflowId: e.WorkflowId,
            State: Enum.Parse<ExecutionState>(e.State),
            StartedAt: e.StartedAt,
            CompletedAt: e.CompletedAt,
            Inputs: e.Inputs is not null ? JsonSerializer.Deserialize<Dictionary<string, object?>>(e.Inputs, JsonOptions) : null,
            Outputs: e.Outputs is not null ? JsonSerializer.Deserialize<Dictionary<string, object?>>(e.Outputs, JsonOptions) : null,
            Error: e.Error,
            TriggeredBy: e.TriggeredBy,
            WorkflowRevision: e.WorkflowRevision,
            BeginToken: e.BeginToken,
            Request: ToRequest(e));

    private static NodeExecutionRecord MapToNodeRecord(ExecutionNodeEntity n) =>
        new NodeExecutionRecord(
            ExecutionId: n.ExecutionId,
            NodeId: n.NodeId,
            State: Enum.Parse<NodeExecutionState>(n.State),
            StartedAt: n.StartedAt,
            CompletedAt: n.CompletedAt,
            Inputs: n.Inputs is not null ? JsonSerializer.Deserialize<Dictionary<string, object?>>(n.Inputs, JsonOptions) : null,
            Outputs: n.Outputs is not null ? JsonSerializer.Deserialize<Dictionary<string, object?>>(n.Outputs, JsonOptions) : null,
            Error: n.Error,
            Duration: n.DurationMs.HasValue ? TimeSpan.FromMilliseconds(n.DurationMs.Value) : default,
            LoopId: n.LoopId,
            LoopIteration: n.LoopIteration,
            Metadata: n.Metadata is not null ? JsonSerializer.Deserialize<Dictionary<string, object?>>(n.Metadata, JsonOptions) : null);
}
