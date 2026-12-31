// <copyright file="SqliteExecutionHistoryRepository.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

using LinqToDB.Async;

namespace Workflow.Persistence.Sqlite.Repositories;

using System.Text.Json;
using LinqToDB;
using LinqToDB.Data;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Sqlite.Data;
using Workflow.Persistence.Sqlite.Data.Entities;

/// <summary>
/// 📊 SQLite-backed implementation of <see cref="IExecutionHistoryRepository"/>~ ✨💖
/// </summary>
/// <remarks>
/// CopilotNote: Execution records use ISO-8601 strings for timestamps and enum .Name for states.
/// Node execution records are upserted by (execution_id, node_id)~ UwU 🌸
/// </remarks>
public sealed class SqliteExecutionHistoryRepository : IExecutionHistoryRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // SQLite has one writer at a time. Others would only collide with it, and wait much longer than it takes.
    private static readonly WriteQueueLimits NodeWrites = new(Writers: 1);

    private const int MostIdsInAQuery = 500;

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
        Decision = e.Decision,
    };

    private readonly WorkflowDataConnectionFactory _factory;
    private readonly WriteQueue<ExecutionNodeEntity> _nodeWrites;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqliteExecutionHistoryRepository"/> class~ 🔌.
    /// </summary>
    /// <param name="factory">The data connection factory.</param>
    public SqliteExecutionHistoryRepository(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _nodeWrites = new WriteQueue<ExecutionNodeEntity>(SaveNodesAsync, SizeOf, NodeWrites);
    }

    /// <inheritdoc/>
    public bool SupportsRequestKeys => true;

    /// <inheritdoc/>
    public async Task<Guid> CreateExecutionAsync(ExecutionRecord record, CancellationToken ct = default)
    {
        var id = record.ExecutionId == Guid.Empty ? Guid.NewGuid() : record.ExecutionId;
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        await db.InsertAsync(ToEntity(id, record), token: ct).ConfigureAwait(false);
        return id;
    }

    /// <inheritdoc/>
    public Task<bool> AcceptExecutionAsync(ExecutionRecord record, CancellationToken ct = default)
        => TryInsertAsync(record with { State = ExecutionState.Pending, Inputs = null, BeginToken = null }, ct);

    /// <inheritdoc/>
    public async Task<ExecutionRecord?> FindByRequestKeyAsync(string caller, string key, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var entity = await db.Executions
            .FirstOrDefaultAsync(e => e.RequestCaller == caller && e.RequestKey == key, token: ct)
            .ConfigureAwait(false);
        return entity is null ? null : MapToRecord(entity);
    }

    /// <inheritdoc/>
    public async Task<bool> BeginExecutionAsync(ExecutionRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record.BeginToken);
        var entity = ToEntity(record.ExecutionId, record with { State = ExecutionState.Running });
        var pending = nameof(ExecutionState.Pending);
        var running = nameof(ExecutionState.Running);

        await using (var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false))
        {
            // The same token: this executor's own begin went through and only the answer was lost.
            var updated = await db.Executions
                .Where(e => e.Id == entity.Id && (e.State == pending || (e.State == running && e.BeginToken == entity.BeginToken)))
                .Set(e => e.State, running)
                .Set(e => e.StartedAt, entity.StartedAt)
                .Set(e => e.Inputs, entity.Inputs)
                .Set(e => e.TriggeredBy, e => entity.TriggeredBy ?? e.TriggeredBy)
                .Set(e => e.WorkflowRevision, entity.WorkflowRevision)
                .Set(e => e.BeginToken, entity.BeginToken)
                .UpdateAsync(token: ct)
                .ConfigureAwait(false);
            if (updated == 1)
            {
                return true;
            }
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
        var id = executionId.ToString();
        var completedAt = endTime.ToString("O");
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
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
                    Guid.Parse(run.WorkflowId),
                    state,
                    DateTimeOffset.Parse(run.StartedAt, null, System.Globalization.DateTimeStyles.RoundtripKind),
                    endTime,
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
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ExecutionRecord>> GetExecutionsInStateAsync(
        ExecutionState state,
        DateTimeOffset startedBefore,
        int limit,
        CancellationToken ct = default)
    {
        var name = state.ToString();
        var before = startedBefore.ToString("O");
        await using var db = _factory.Create();
        var items = await db.Executions
            .Where(e => e.State == name && string.Compare(e.StartedAt, before, StringComparison.Ordinal) < 0)
            .OrderBy(e => e.StartedAt)
            .Take(limit)
            .Select(WithoutValues)
            .ToListAsync(token: ct)
            .ConfigureAwait(false);
        return items.Select(MapToRecord).ToList();
    }

    /// <inheritdoc/>
    public async Task<ExecutionRecord?> GetExecutionAsync(Guid executionId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var entity = await db.Executions
            .FirstOrDefaultAsync(e => e.Id == executionId.ToString(), token: ct)
            .ConfigureAwait(false);

        return entity is null ? null : MapToRecord(entity);
    }

    /// <inheritdoc/>
    public async Task<ExecutionRecord?> GetExecutionSummaryAsync(Guid executionId, CancellationToken ct = default)
    {
        var id = executionId.ToString();
        await using var db = _factory.Create();
        var entity = await db.Executions.Where(e => e.Id == id).Select(WithoutValues).FirstOrDefaultAsync(token: ct).ConfigureAwait(false);
        return entity is null ? null : MapToRecord(entity);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<Guid, ExecutionRecord>> GetExecutionSummariesAsync(IReadOnlyCollection<Guid> executionIds, CancellationToken ct = default)
    {
        var found = new Dictionary<Guid, ExecutionRecord>();
        await using var db = _factory.Create();
        foreach (var ids in executionIds.Distinct().Select(id => id.ToString()).Chunk(MostIdsInAQuery))
        {
            foreach (var entity in await db.Executions.Where(e => ids.Contains(e.Id)).Select(WithoutValues).ToListAsync(token: ct).ConfigureAwait(false))
            {
                var run = MapToRecord(entity);
                found.Add(run.ExecutionId, run);
            }
        }

        return found;
    }

    /// <inheritdoc/>
    public async Task<PagedResult<ExecutionRecord>> FindExecutionsAsync(
        Guid? workflowId,
        ExecutionFilter filter,
        Pagination pagination,
        CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var query = db.Executions.AsQueryable();
        if (workflowId is { } id)
        {
            var workflow = id.ToString();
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
            var after = filter.StartedAfter.Value.ToString("O");
            query = query.Where(e => string.Compare(e.StartedAt, after, StringComparison.Ordinal) >= 0);
        }

        if (filter.StartedBefore.HasValue)
        {
            var before = filter.StartedBefore.Value.ToString("O");
            query = query.Where(e => string.Compare(e.StartedAt, before, StringComparison.Ordinal) <= 0);
        }

        var totalCount = await query.CountAsync(token: ct).ConfigureAwait(false);
        var items = await query
            .OrderByDescending(e => e.StartedAt)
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
    }

    /// <inheritdoc/>
    public Task RecordNodeExecutionAsync(NodeExecutionRecord nodeRecord, CancellationToken ct = default)
    {
        var execIdStr = nodeRecord.ExecutionId.ToString();

        // Every record is its own row: a node runs once per loop iteration / branch and once per
        // retry attempt, and each run keeps its own inputs, iteration and scope. (This used to upsert
        // on (execution, node), so later runs overwrote earlier ones.) The engine writes one record
        // per outcome — there is no separate "running" row to update~
        var entity = new ExecutionNodeEntity
        {
            ExecutionId = execIdStr,
            NodeId = nodeRecord.NodeId,
            State = nodeRecord.State.ToString(),
            StartedAt = nodeRecord.StartedAt.ToString("O"),
            CompletedAt = nodeRecord.CompletedAt?.ToString("O"),
            Inputs = nodeRecord.Inputs is not null
                ? JsonSerializer.Serialize(nodeRecord.Inputs, JsonOptions)
                : null,
            Outputs = nodeRecord.Outputs is not null
                ? JsonSerializer.Serialize(nodeRecord.Outputs, JsonOptions)
                : null,
            Error = nodeRecord.Error,
            DurationMs = nodeRecord.Duration == default
                ? null
                : (long)nodeRecord.Duration.TotalMilliseconds,
            // Phase 2.2.3-followup: persist loop/subgraph/metadata fields~ 🗂️
            LoopId = nodeRecord.LoopId,
            LoopIteration = nodeRecord.LoopIteration,
            SubGraphId = ExtractSubGraphId(nodeRecord),
            MetadataJson = SerializeMetadata(nodeRecord),
        };

        return _nodeWrites.WriteAsync(entity, ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<NodeExecutionRecord>> GetNodeExecutionsAsync(
        Guid executionId,
        CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var items = await db.ExecutionNodes
            .Where(n => n.ExecutionId == executionId.ToString())
            .OrderBy(n => n.StartedAt)
            .ToListAsync(token: ct)
            .ConfigureAwait(false);

        return items.Select(MapToNodeRecord).ToList();
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<NodeState>> GetNodeStatesAsync(Guid executionId, CancellationToken ct = default)
    {
        var id = executionId.ToString();
        await using var db = _factory.Create();
        var nodes = await db.ExecutionNodes
            .Where(n => n.ExecutionId == id)
            .OrderBy(n => n.StartedAt)
            .Select(n => new { n.NodeId, n.State, n.StartedAt, n.CompletedAt })
            .ToListAsync(token: ct)
            .ConfigureAwait(false);
        return nodes
            .Select(n => new NodeState(
                n.NodeId,
                Enum.Parse<NodeExecutionState>(n.State),
                DateTimeOffset.Parse(n.StartedAt, null, System.Globalization.DateTimeStyles.RoundtripKind),
                n.CompletedAt is null ? null : DateTimeOffset.Parse(n.CompletedAt, null, System.Globalization.DateTimeStyles.RoundtripKind)))
            .ToList();
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static ExecutionEntity ToEntity(Guid id, ExecutionRecord record) =>
        new ExecutionEntity
    {
        Id = id.ToString(),
        WorkflowId = record.WorkflowId.ToString(),
        State = record.State.ToString(),
        StartedAt = record.StartedAt.ToString("O"),
        CompletedAt = record.CompletedAt?.ToString("O"),
        Inputs = record.Inputs is not null ? JsonSerializer.Serialize(record.Inputs, JsonOptions) : null,
        Outputs = record.Outputs is not null ? JsonSerializer.Serialize(record.Outputs, JsonOptions) : null,
        Error = record.Error,
        TriggeredBy = record.TriggeredBy,
        WorkflowRevision = record.WorkflowRevision,
        BeginToken = record.BeginToken?.ToString(),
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

    private static long SizeOf(ExecutionNodeEntity node)
        => (node.Inputs?.Length ?? 0L) + (node.Outputs?.Length ?? 0L) + (node.MetadataJson?.Length ?? 0L) + (node.Error?.Length ?? 0L);

    // All or none, as the queue wants it.
    private async Task SaveNodesAsync(IReadOnlyList<ExecutionNodeEntity> nodes)
    {
        await using var db = await _factory.CreateForWritingAsync().ConfigureAwait(false);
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
        catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode is not (5 or 6))
        {
            // Before the commit, so nothing is saved. Not when another writer has the lock (5 and 6).
            throw new BatchRefusedException(ex);
        }

        await tx.CommitAsync().ConfigureAwait(false);
    }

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

    private static ExecutionRecord MapToRecord(ExecutionEntity entity)
    {
        return new ExecutionRecord(
            ExecutionId: Guid.Parse(entity.Id),
            WorkflowId: Guid.Parse(entity.WorkflowId),
            State: Enum.Parse<ExecutionState>(entity.State),
            StartedAt: DateTimeOffset.Parse(entity.StartedAt, null, System.Globalization.DateTimeStyles.RoundtripKind),
            CompletedAt: entity.CompletedAt is not null
                ? DateTimeOffset.Parse(entity.CompletedAt, null, System.Globalization.DateTimeStyles.RoundtripKind)
                : null,
            Inputs: entity.Inputs is not null
                ? JsonSerializer.Deserialize<Dictionary<string, object?>>(entity.Inputs, JsonOptions)
                : null,
            Outputs: entity.Outputs is not null
                ? JsonSerializer.Deserialize<Dictionary<string, object?>>(entity.Outputs, JsonOptions)
                : null,
            Error: entity.Error,
            TriggeredBy: entity.TriggeredBy,
            WorkflowRevision: entity.WorkflowRevision,
            BeginToken: entity.BeginToken is null ? null : Guid.Parse(entity.BeginToken),
            Request: ToRequest(entity))
        {
            Decision = entity.Decision,
        };
    }

    private static NodeExecutionRecord MapToNodeRecord(ExecutionNodeEntity entity)
    {
        var duration = entity.DurationMs.HasValue
            ? TimeSpan.FromMilliseconds(entity.DurationMs.Value)
            : default;

        // Phase 2.2.3-followup: restore Metadata from the two sources:
        // (a) the SubGraphId column (always keyed "subGraphId" in Metadata when present)
        // (b) the MetadataJson column (arbitrary extra keys stored as JSON dict)
        // Merge them so consumers see a single unified Metadata dictionary~ 🗂️
        var metadata = BuildMetadata(entity);

        return new NodeExecutionRecord(
            ExecutionId: Guid.Parse(entity.ExecutionId),
            NodeId: entity.NodeId,
            State: Enum.Parse<NodeExecutionState>(entity.State),
            StartedAt: DateTimeOffset.Parse(entity.StartedAt, null, System.Globalization.DateTimeStyles.RoundtripKind),
            CompletedAt: entity.CompletedAt is not null
                ? DateTimeOffset.Parse(entity.CompletedAt, null, System.Globalization.DateTimeStyles.RoundtripKind)
                : null,
            Inputs: entity.Inputs is not null
                ? JsonSerializer.Deserialize<Dictionary<string, object?>>(entity.Inputs, JsonOptions)
                : null,
            Outputs: entity.Outputs is not null
                ? JsonSerializer.Deserialize<Dictionary<string, object?>>(entity.Outputs, JsonOptions)
                : null,
            Error: entity.Error,
            Duration: duration,
            LoopId: entity.LoopId,
            LoopIteration: entity.LoopIteration,
            Metadata: metadata);
    }

    // ── Metadata helpers ─────────────────────────────────────────────────────

    /// <summary>
    /// Extracts the <c>subGraphId</c> value from the record's <c>Metadata</c> dictionary.
    /// Returns <see langword="null"/> if <c>Metadata</c> is null or doesn't contain the key~ 🌿.
    /// CopilotNote: SubGraphId is stored as a first-class column for queryability, but also
    /// lives in <c>Metadata["subGraphId"]</c> on the model to keep the read path uniform~ 💖.
    /// </summary>
    private static string? ExtractSubGraphId(NodeExecutionRecord record)
        => record.Metadata?.TryGetValue("subGraphId", out var id) == true
            ? id?.ToString()
            : null;

    /// <summary>
    /// Serializes the record's <c>Metadata</c> dictionary to JSON, excluding the <c>subGraphId</c>
    /// key (which is stored in its own dedicated column)~ 🗂️.
    /// Returns <see langword="null"/> when no remaining keys exist after exclusion.
    /// </summary>
    private static string? SerializeMetadata(NodeExecutionRecord record)
    {
        if (record.Metadata is null || record.Metadata.Count == 0)
        {
            return null;
        }

        // Exclude subGraphId — it lives in its own column
        var extra = record.Metadata
            .Where(kv => kv.Key != "subGraphId")
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        return extra.Count > 0 ? JsonSerializer.Serialize(extra, JsonOptions) : null;
    }

    /// <summary>
    /// Reconstructs the unified <c>Metadata</c> dictionary from the entity's dedicated columns
    /// and the JSON metadata blob~ 🗂️.
    /// </summary>
    private static IReadOnlyDictionary<string, object?>? BuildMetadata(ExecutionNodeEntity entity)
    {
        Dictionary<string, object?>? result = null;

        // Restore subGraphId from dedicated column~ 🌿
        if (entity.SubGraphId is not null)
        {
            // CopilotNote: result is guaranteed null here (first possible initialisation path),
            // so assign directly rather than using ??= to avoid the "dead conditional" analyser warning.
            result = new Dictionary<string, object?> { ["subGraphId"] = entity.SubGraphId };
        }

        // Merge any extra keys from the JSON metadata blob
        if (entity.MetadataJson is not null)
        {
            var extra = JsonSerializer.Deserialize<Dictionary<string, object?>>(entity.MetadataJson, JsonOptions);
            if (extra is { Count: > 0 })
            {
                result ??= new Dictionary<string, object?>();
                foreach (var (key, value) in extra)
                {
                    result[key] = value;
                }
            }
        }

        return result;
    }
}
