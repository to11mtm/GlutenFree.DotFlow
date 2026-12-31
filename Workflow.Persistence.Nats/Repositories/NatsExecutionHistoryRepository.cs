// <copyright file="NatsExecutionHistoryRepository.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Nats.Repositories;

using NATS.Client.KeyValueStore;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Nats.Internal;

/// <summary>
/// 📊 NATS KV-backed implementation of <see cref="IExecutionHistoryRepository"/>~ ✨💖
/// </summary>
/// <remarks>
/// CopilotNote: Two KV buckets are used:
/// <list type="bullet">
///   <item><c>WF_EXECUTIONS</c> — one entry per execution, key = <c>{executionId}</c>.</item>
///   <item><c>WF_EXEC_NODES</c> — one entry per node record, key = <c>{executionId}:{nodeId}</c>.</item>
/// </list>
/// Filtering/pagination for <c>GetExecutionsForWorkflowAsync</c> is done in-memory since
/// NATS KV has no server-side query support~ 🧠
/// </remarks>
public sealed class NatsExecutionHistoryRepository : IExecutionHistoryRepository
{
    /// <summary>NATS KV bucket name for execution records~ 📊.</summary>
    public const string ExecutionsBucket = "WF_EXECUTIONS";

    /// <summary>NATS KV bucket name for node execution records~ 🌸.</summary>
    public const string NodesBucket = "WF_EXEC_NODES";

    private readonly INatsKVStore _execStore;
    private readonly INatsKVStore _nodeStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="NatsExecutionHistoryRepository"/> class~ 🔌.
    /// </summary>
    /// <param name="execStore">The KV store for execution records.</param>
    /// <param name="nodeStore">The KV store for node execution records.</param>
    public NatsExecutionHistoryRepository(INatsKVStore execStore, INatsKVStore nodeStore)
    {
        _execStore = execStore ?? throw new ArgumentNullException(nameof(execStore));
        _nodeStore = nodeStore ?? throw new ArgumentNullException(nameof(nodeStore));
    }

    /// <inheritdoc/>
    public async Task<Guid> CreateExecutionAsync(ExecutionRecord record, CancellationToken ct = default)
    {
        var id = record.ExecutionId == Guid.Empty ? Guid.NewGuid() : record.ExecutionId;
        var actual = record with { ExecutionId = id };

        await _execStore.PutAsync(id.ToString(), NatsJsonHelper.Serialize(actual), cancellationToken: ct)
            .ConfigureAwait(false);

        return id;
    }

    /// <inheritdoc/>
    public bool SupportsRequestKeys => false; // nothing here keeps a second value unique

    /// <inheritdoc/>
    public Task<bool> AcceptExecutionAsync(ExecutionRecord record, CancellationToken ct = default)
        => record.Request is null or { Key: null, Callback: null }
            ? TryCreateAsync(record with { State = ExecutionState.Pending, Inputs = null, BeginToken = null }, ct)
            : throw NoRequestKeys();

    /// <inheritdoc/>
    public Task<ExecutionRecord?> FindByRequestKeyAsync(string caller, string key, CancellationToken ct = default) => throw NoRequestKeys();

    /// <inheritdoc/>
    public async Task<bool> BeginExecutionAsync(ExecutionRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record.BeginToken);
        var begun = record with { State = ExecutionState.Running };
        while (true)
        {
            if (await GetEntryAsync(record.ExecutionId.ToString(), ct).ConfigureAwait(false) is not { } found)
            {
                if (await TryCreateAsync(begun, ct).ConfigureAwait(false))
                {
                    return true;
                }

                continue; // it appeared in between: look at what it is
            }

            var (existing, revision) = found;
            if (existing.State == ExecutionState.Running && existing.BeginToken == record.BeginToken)
            {
                return true; // this executor's own begin went through and only the answer was lost
            }

            if (existing.State != ExecutionState.Pending)
            {
                return false;
            }

            if (await TryReplaceAsync(begun with { TriggeredBy = begun.TriggeredBy ?? existing.TriggeredBy, Request = existing.Request }, revision, ct).ConfigureAwait(false))
            {
                return true;
            }
        }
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
        while (true)
        {
            if (await GetEntryAsync(executionId.ToString(), ct).ConfigureAwait(false) is not { } found)
            {
                return EndExecutionResult.Missing;
            }

            var (existing, revision) = found;
            if (existing.State.IsTerminal() || (onlyFrom is { } required && existing.State != required))
            {
                return EndExecutionResult.Unchanged;
            }

            if (await TryReplaceAsync(existing with { State = state, CompletedAt = endTime, Error = error, Outputs = outputs }, revision, ct).ConfigureAwait(false))
            {
                return EndExecutionResult.Ended;
            }
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ExecutionRecord>> GetExecutionsInStateAsync(
        ExecutionState state,
        DateTimeOffset startedBefore,
        int limit,
        CancellationToken ct = default)
    {
        // Reads every run: the store can't search by state.
        var found = new List<ExecutionRecord>();
        await foreach (var key in _execStore.GetKeysAsync(cancellationToken: ct).ConfigureAwait(false))
        {
            var record = await GetExecutionDocAsync(key, ct).ConfigureAwait(false);
            if (record is not null && record.State == state && record.StartedAt < startedBefore)
            {
                found.Add(record);
            }
        }

        return found.OrderBy(r => r.StartedAt).Take(limit).Select(r => r with { Inputs = null, Outputs = null }).ToList();
    }

    /// <inheritdoc/>
    public async Task<ExecutionRecord?> GetExecutionAsync(Guid executionId, CancellationToken ct = default)
        => await GetExecutionDocAsync(executionId.ToString(), ct).ConfigureAwait(false);

    /// <inheritdoc/>
    public async Task<PagedResult<ExecutionRecord>> FindExecutionsAsync(
        Guid? workflowId,
        ExecutionFilter filter,
        Pagination pagination,
        CancellationToken ct = default)
    {
        // CopilotNote: Scan all execution keys and filter in-memory by workflowId~ 🧠
        var all = new List<ExecutionRecord>();

        await foreach (var key in _execStore.GetKeysAsync(cancellationToken: ct).ConfigureAwait(false))
        {
            var rec = await GetExecutionDocAsync(key, ct).ConfigureAwait(false);
            if (rec is not null && (workflowId is null || rec.WorkflowId == workflowId)
                && (filter.CorrelationId is null || rec.Request?.CorrelationId == filter.CorrelationId))
            {
                all.Add(rec);
            }
        }

        // Apply filter
        var filtered = all.AsEnumerable();

        if (filter.States is { Length: > 0 })
        {
            filtered = filtered.Where(e => filter.States.Contains(e.State));
        }

        if (filter.StartedAfter.HasValue)
        {
            filtered = filtered.Where(e => e.StartedAt >= filter.StartedAfter.Value);
        }

        if (filter.StartedBefore.HasValue)
        {
            filtered = filtered.Where(e => e.StartedAt <= filter.StartedBefore.Value);
        }

        var list = filtered.OrderByDescending(e => e.StartedAt).ToList();
        var totalCount = list.Count;
        var paged = list.Skip(pagination.Skip).Take(pagination.PageSize).Select(e => e with { Inputs = null, Outputs = null }).ToList();

        return new PagedResult<ExecutionRecord>(paged, totalCount, pagination.Page, pagination.PageSize);
    }

    /// <inheritdoc/>
    public async Task RecordNodeExecutionAsync(NodeExecutionRecord nodeRecord, CancellationToken ct = default)
    {
        // Every record is its own entry: one per loop iteration / branch and per retry attempt. The
        // key used to be {executionId}-{nodeId}, so later runs overwrote earlier ones. The execution
        // prefix is unchanged, so reads (and anything sweeping by execution) still find them~
        var key = $"{nodeRecord.ExecutionId}-{NatsKeyText.Encode(nodeRecord.NodeId)}-{Guid.NewGuid():N}";

        await _nodeStore.PutAsync(key, NatsJsonHelper.Serialize(nodeRecord), cancellationToken: ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<NodeExecutionRecord>> GetNodeExecutionsAsync(
        Guid executionId,
        CancellationToken ct = default)
    {
        var prefix = $"{executionId}-";
        var result = new List<NodeExecutionRecord>();

        await foreach (var key in _nodeStore.GetKeysAsync(cancellationToken: ct).ConfigureAwait(false))
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                var entry = await _nodeStore.GetEntryAsync<string>(key, cancellationToken: ct)
                    .ConfigureAwait(false);

                if (entry.Operation == NatsKVOperation.Put && entry.Value is not null)
                {
                    var rec = NatsJsonHelper.Deserialize<NodeExecutionRecord>(entry.Value);
                    if (rec is not null)
                    {
                        result.Add(rec);
                    }
                }
            }
            catch (NatsKVKeyNotFoundException)
            {
                // Key was deleted between listing and reading — skip it~ 🙈
            }
            catch (NatsKVKeyDeletedException)
            {
                // Key was deleted between listing and reading — skip it~ 🙈
            }
        }

        // Keys carry no order; return runs in the order they started, like the SQL stores~
        return result.OrderBy(r => r.StartedAt).ToList();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private async Task<ExecutionRecord?> GetExecutionDocAsync(string key, CancellationToken ct)
        => (await GetEntryAsync(key, ct).ConfigureAwait(false))?.Record;

    private async Task<(ExecutionRecord Record, ulong Revision)?> GetEntryAsync(string key, CancellationToken ct)
    {
        try
        {
            var entry = await _execStore.GetEntryAsync<string>(key, cancellationToken: ct)
                .ConfigureAwait(false);

            return entry.Operation == NatsKVOperation.Put && entry.Value is not null
                && NatsJsonHelper.Deserialize<ExecutionRecord>(entry.Value) is { } record
                ? (record, entry.Revision)
                : null;
        }
        catch (Exception ex) when (ex is NatsKVKeyNotFoundException or NatsKVKeyDeletedException)
        {
            return null;
        }
    }

    private async Task<bool> TryCreateAsync(ExecutionRecord record, CancellationToken ct)
    {
        var result = await _execStore
            .TryCreateAsync(record.ExecutionId.ToString(), NatsJsonHelper.Serialize(record), cancellationToken: ct)
            .ConfigureAwait(false);
        return result.Success
            || (result.Error is NatsKVCreateException or NatsKVWrongLastRevisionException ? false : throw result.Error);
    }

    // Writes only if nobody wrote since the revision that was read.
    private async Task<bool> TryReplaceAsync(ExecutionRecord record, ulong revision, CancellationToken ct)
    {
        var result = await _execStore
            .TryUpdateAsync(record.ExecutionId.ToString(), NatsJsonHelper.Serialize(record), revision, cancellationToken: ct)
            .ConfigureAwait(false);
        return result.Success || (result.Error is NatsKVWrongLastRevisionException ? false : throw result.Error);
    }

    private static NotSupportedException NoRequestKeys() => new("Idempotency keys and callbacks need SQLite or Postgres for the run history.");
}
