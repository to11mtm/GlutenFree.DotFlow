// <copyright file="IExecutionHistoryRepository.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Abstractions;

using Workflow.Core.Models;
using Workflow.Persistence.Models;

/// <summary>
/// 📊 Repository for tracking workflow execution history and per-node execution records~ ✨💖
/// </summary>
/// <remarks>
/// A run is accepted, begun and ended, each with a conditional write, so two executors can't both run it and its
/// first result can't be replaced. A failed call throws; a returned "no" always means that the condition didn't hold.
/// </remarks>
public interface IExecutionHistoryRepository
{
    /// <summary>Gets a value indicating whether the store can keep a caller's request key unique. If not, a run with one can't be accepted.</summary>
    bool SupportsRequestKeys { get; }

    /// <summary>
    /// Inserts a record as it is and returns its ID. For a run that is started, use <see cref="AcceptExecutionAsync"/>
    /// and <see cref="BeginExecutionAsync"/>.
    /// </summary>
    Task<Guid> CreateExecutionAsync(ExecutionRecord record, CancellationToken ct = default);

    /// <summary>Records a run that is about to be started, as <see cref="ExecutionState.Pending"/>. Its inputs are ignored.</summary>
    /// <param name="record">The run.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>false</c> when there already is a run with this id or request key; nothing is changed then.</returns>
    /// <exception cref="NotSupportedException">The request has a key or callback, and this store can't keep it.</exception>
    Task<bool> AcceptExecutionAsync(ExecutionRecord record, CancellationToken ct = default);

    /// <summary>Finds the run that a caller started with a request key.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="key">The key.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The run, or <c>null</c>.</returns>
    /// <exception cref="NotSupportedException"><see cref="SupportsRequestKeys"/> is false.</exception>
    Task<ExecutionRecord?> FindByRequestKeyAsync(string caller, string key, CancellationToken ct = default);

    /// <summary>
    /// Turns a pending run into a running one, with the start time, inputs, revision and begin token of
    /// <paramref name="record"/>. A run that nobody accepted is inserted. Only one executor gets <c>true</c>, and it
    /// gets it again when it repeats the call with the same begin token.
    /// </summary>
    /// <param name="record">The run, with a <c>BeginToken</c> that no other executor has.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>false</c> when another executor has the run or it already ended: don't run it.</returns>
    Task<bool> BeginExecutionAsync(ExecutionRecord record, CancellationToken ct = default);

    /// <summary>
    /// Records how a run ended, unless it already has an end: the first result stays. If the run's request named a
    /// callback, the notice about it is written in the same transaction (see <see cref="ICompletionNotices"/>).
    /// So is the removal of the run's waits (see <see cref="IRunWaitStore"/>).
    /// </summary>
    /// <param name="executionId">The run.</param>
    /// <param name="state">A terminal state.</param>
    /// <param name="endTime">When it ended.</param>
    /// <param name="error">Why, for a failed or cancelled run.</param>
    /// <param name="onlyFrom">Ends the run only if it is in this state (<c>null</c>: any unfinished state).</param>
    /// <param name="outputs">
    /// The results of a completed run. Pass values that are sure to serialise: this call fails if they don't.
    /// <c>null</c> says that there are none to show, an empty map that the run had no results.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether this call ended it.</returns>
    Task<EndExecutionResult> EndExecutionAsync(
        Guid executionId,
        ExecutionState state,
        DateTimeOffset endTime,
        string? error = null,
        ExecutionState? onlyFrom = null,
        IReadOnlyDictionary<string, object?>? outputs = null,
        CancellationToken ct = default);

    /// <summary>Gets the oldest runs of all workflows in <paramref name="state"/> that started before a time.</summary>
    /// <param name="state">The state, usually an unfinished one.</param>
    /// <param name="startedBefore">The time (exclusive).</param>
    /// <param name="limit">The most runs to return.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The runs, oldest first, without their inputs and outputs, like <see cref="GetExecutionSummaryAsync"/>.</returns>
    Task<IReadOnlyList<ExecutionRecord>> GetExecutionsInStateAsync(
        ExecutionState state,
        DateTimeOffset startedBefore,
        int limit,
        CancellationToken ct = default);

    /// <summary>
    /// Gets an execution record by ID, with its inputs and outputs, which can be megabytes. Returns <c>null</c> if not found~ 🔍.
    /// If you don't need them, use <see cref="GetExecutionSummaryAsync"/>.
    /// </summary>
    Task<ExecutionRecord?> GetExecutionAsync(Guid executionId, CancellationToken ct = default);

    /// <summary>
    /// Gets everything about a run but its inputs and outputs: they are <c>null</c> here even if there are some, so don't conclude anything
    /// from that. Like the full record, it has all that was saved before the call.
    /// </summary>
    /// <param name="executionId">The run.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The run, or <c>null</c>.</returns>
    async Task<ExecutionRecord?> GetExecutionSummaryAsync(Guid executionId, CancellationToken ct = default)
        => await GetExecutionAsync(executionId, ct).ConfigureAwait(false) is { } record ? record with { Inputs = null, Outputs = null } : null;

    /// <summary>Gets several runs like <see cref="GetExecutionSummaryAsync"/>. Fails as a whole if one of them can't be read.</summary>
    /// <param name="executionIds">The runs.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Those that exist, by id.</returns>
    async Task<IReadOnlyDictionary<Guid, ExecutionRecord>> GetExecutionSummariesAsync(IReadOnlyCollection<Guid> executionIds, CancellationToken ct = default)
    {
        var found = new Dictionary<Guid, ExecutionRecord>();
        foreach (var id in executionIds.Distinct())
        {
            if (await GetExecutionSummaryAsync(id, ct).ConfigureAwait(false) is { } run)
            {
                found.Add(id, run);
            }
        }

        return found;
    }

    /// <summary>Gets a filtered, paginated list of executions for a given workflow, like <see cref="FindExecutionsAsync"/>~ 📄.</summary>
    Task<PagedResult<ExecutionRecord>> GetExecutionsForWorkflowAsync(
        Guid workflowId,
        ExecutionFilter filter,
        Pagination pagination,
        CancellationToken ct = default) => FindExecutionsAsync(workflowId, filter, pagination, ct);

    /// <summary>
    /// Gets a filtered, paginated list of the runs of one workflow or of all, newest first. Without their inputs and outputs, which are
    /// <c>null</c> here even if there are some: <see cref="GetExecutionAsync"/> has them.
    /// </summary>
    /// <param name="workflowId">The workflow; <c>null</c> for all.</param>
    /// <param name="filter">The filter.</param>
    /// <param name="pagination">The page.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The page.</returns>
    Task<PagedResult<ExecutionRecord>> FindExecutionsAsync(
        Guid? workflowId,
        ExecutionFilter filter,
        Pagination pagination,
        CancellationToken ct = default);

    /// <summary>
    /// Records a node-level execution event~ 🌸. Each call adds a record. It returns when the record is saved; a store may save those of
    /// several calls together.
    /// </summary>
    Task RecordNodeExecutionAsync(NodeExecutionRecord nodeRecord, CancellationToken ct = default);

    /// <summary>
    /// Gets all node execution records for a given execution, with what went in and came out of each~ 📋. If you only need to know how they went,
    /// use <see cref="GetNodeStatesAsync"/>.
    /// </summary>
    Task<IReadOnlyList<NodeExecutionRecord>> GetNodeExecutionsAsync(Guid executionId, CancellationToken ct = default);

    /// <summary>Gets how the nodes of a run went: an entry for each record, in the same order as <see cref="GetNodeExecutionsAsync"/>.</summary>
    /// <param name="executionId">The run.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The states.</returns>
    async Task<IReadOnlyList<NodeState>> GetNodeStatesAsync(Guid executionId, CancellationToken ct = default)
        => (await GetNodeExecutionsAsync(executionId, ct).ConfigureAwait(false))
            .Select(n => new NodeState(n.NodeId, n.State, n.StartedAt, n.CompletedAt))
            .ToList();
}

