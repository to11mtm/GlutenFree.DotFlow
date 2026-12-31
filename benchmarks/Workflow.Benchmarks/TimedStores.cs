namespace Workflow.Benchmarks;

using System.Collections.Concurrent;
using System.Diagnostics;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>The history of the real store, timed; it also tells when the end of a run is saved.</summary>
internal sealed class TimedHistory : IExecutionHistoryRepository
{
    private readonly IExecutionHistoryRepository inner;

    public TimedHistory(Store store)
    {
        this.inner = store.Provider!.ExecutionHistory;
    }
    private int nodesUnderWay;
    private int nodesLost;

    /// <summary>Node records that are being written. The records of a loop's body aren't waited for by the run.</summary>
    public int NodesUnderWay => Volatile.Read(ref this.nodesUnderWay);

    /// <summary>Node records that could not be written. The engine carries on without them.</summary>
    public int NodesLost => Volatile.Read(ref this.nodesLost);

    /// <summary>When each run's end was saved, as a stopwatch timestamp.</summary>
    public ConcurrentDictionary<Guid, long> Ended { get; } = new();

    public bool SupportsRequestKeys => inner.SupportsRequestKeys;

    public Task<Guid> CreateExecutionAsync(ExecutionRecord record, CancellationToken ct = default) => inner.CreateExecutionAsync(record, ct);

    public Task<bool> AcceptExecutionAsync(ExecutionRecord record, CancellationToken ct = default)
        => WriteAsync("history.accept", () => inner.AcceptExecutionAsync(record, ct));

    public Task<ExecutionRecord?> FindByRequestKeyAsync(string caller, string key, CancellationToken ct = default) => inner.FindByRequestKeyAsync(caller, key, ct);

    public Task<bool> BeginExecutionAsync(ExecutionRecord record, CancellationToken ct = default)
        => WriteAsync("history.begin", () => inner.BeginExecutionAsync(record, ct));

    public async Task<EndExecutionResult> EndExecutionAsync(
        Guid executionId,
        ExecutionState state,
        DateTimeOffset endTime,
        string? error = null,
        ExecutionState? onlyFrom = null,
        IReadOnlyDictionary<string, object?>? outputs = null,
        CancellationToken ct = default)
    {
        var result = await WriteAsync("history.end", () => inner.EndExecutionAsync(executionId, state, endTime, error, onlyFrom, outputs, ct)).ConfigureAwait(false);
        this.Ended.TryAdd(executionId, Stopwatch.GetTimestamp());
        return result;
    }

    public Task<IReadOnlyList<ExecutionRecord>> GetExecutionsInStateAsync(ExecutionState state, DateTimeOffset startedBefore, int limit, CancellationToken ct = default)
        => inner.GetExecutionsInStateAsync(state, startedBefore, limit, ct);

    public Task<ExecutionRecord?> GetExecutionAsync(Guid executionId, CancellationToken ct = default)
        => Probe.TimeAsync("history.get", () => inner.GetExecutionAsync(executionId, ct));

    public Task<ExecutionRecord?> GetExecutionSummaryAsync(Guid executionId, CancellationToken ct = default)
        => Probe.TimeAsync("history.summary", () => inner.GetExecutionSummaryAsync(executionId, ct));

    public Task<IReadOnlyDictionary<Guid, ExecutionRecord>> GetExecutionSummariesAsync(IReadOnlyCollection<Guid> executionIds, CancellationToken ct = default)
        => inner.GetExecutionSummariesAsync(executionIds, ct);

    public Task<IReadOnlyList<NodeState>> GetNodeStatesAsync(Guid executionId, CancellationToken ct = default) => inner.GetNodeStatesAsync(executionId, ct);

    public Task<PagedResult<ExecutionRecord>> FindExecutionsAsync(Guid? workflowId, ExecutionFilter filter, Pagination pagination, CancellationToken ct = default)
        => inner.FindExecutionsAsync(workflowId, filter, pagination, ct);

    public async Task RecordNodeExecutionAsync(NodeExecutionRecord nodeRecord, CancellationToken ct = default)
    {
        Interlocked.Increment(ref this.nodesUnderWay);
        try
        {
            await WriteAsync("history.node", async () =>
            {
                await inner.RecordNodeExecutionAsync(nodeRecord, ct).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref this.nodesLost);
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref this.nodesUnderWay);
        }
    }

    public Task<IReadOnlyList<NodeExecutionRecord>> GetNodeExecutionsAsync(Guid executionId, CancellationToken ct = default) => inner.GetNodeExecutionsAsync(executionId, ct);

    // The time includes the wait for the other writers, wherever they wait.
    private static Task<T> WriteAsync<T>(string name, Func<Task<T>> write) => Probe.TimeAsync(name, write);
}

/// <summary>The ownership rows of the real store, timed; checkpoints also by size.</summary>
internal sealed class TimedOwnership(IExecutionOwnershipStore inner) : IExecutionOwnershipStore
{
    private long checkpointBytes;

    public long CheckpointBytes => Interlocked.Read(ref this.checkpointBytes);

    public Task<bool> TryCreateAsync(Guid executionId, Guid workflowId, string owner, bool resumable, CancellationToken ct = default)
        => Probe.TimeAsync("owner.create", () => inner.TryCreateAsync(executionId, workflowId, owner, resumable, ct));

    public Task<bool> TrySaveCheckpointAsync(Guid executionId, string owner, long sequence, byte[] checkpoint, CancellationToken ct = default)
    {
        Interlocked.Add(ref this.checkpointBytes, checkpoint.Length);
        return Probe.TimeAsync("owner.checkpoint", () => inner.TrySaveCheckpointAsync(executionId, owner, sequence, checkpoint, ct));
    }

    public Task<bool> TryClaimAsync(Guid executionId, string expectedOwner, string newOwner, CancellationToken ct = default)
        => Probe.TimeAsync(expectedOwner == newOwner ? "owner.check" : "owner.claim", () => inner.TryClaimAsync(executionId, expectedOwner, newOwner, ct));

    public Task<ExecutionOwnership?> GetAsync(Guid executionId, CancellationToken ct = default) => Probe.TimeAsync("owner.get", () => inner.GetAsync(executionId, ct));

    public Task<IReadOnlyList<ExecutionOwnership>> ListAsync(CancellationToken ct = default) => Probe.TimeAsync("owner.list", () => inner.ListAsync(ct));

    public Task<bool> TryRemoveAsync(Guid executionId, string owner, CancellationToken ct = default)
        => Probe.TimeAsync("owner.remove", () => inner.TryRemoveAsync(executionId, owner, ct));
}

/// <summary>The waits of the real store, timed; it also tells how many runs were parked.</summary>
internal sealed class TimedWaits(IRunWaitStore inner) : IRunWaitStore
{
    private int parked;

    public int Parked => Volatile.Read(ref this.parked);

    public async Task<ParkResult> TryParkAsync(ParkedRun run, CancellationToken ct = default)
    {
        var result = await Probe.TimeAsync("wait.park", () => inner.TryParkAsync(run, ct)).ConfigureAwait(false);
        if (result == ParkResult.Parked)
        {
            Interlocked.Increment(ref this.parked);
        }

        return result;
    }

    public Task<bool> AnnounceAsync(Guid executionId, string nodeId, string type, CancellationToken ct = default)
        => inner.AnnounceAsync(executionId, nodeId, type, ct);

    public Task<ApprovalClaim> OpenApprovalAsync(Guid executionId, string nodeId, NewApproval approval, CancellationToken ct = default)
        => inner.OpenApprovalAsync(executionId, nodeId, approval, ct);

    public Task<bool> ReplaceApprovalAsync(ApprovalHolder holder, string type, string reference, Guid by, DateTimeOffset at, CancellationToken ct = default)
        => inner.ReplaceApprovalAsync(holder, type, reference, by, at, ct);

    public Task<ApprovalHolder?> FindApprovalAsync(string type, string reference, CancellationToken ct = default)
        => inner.FindApprovalAsync(type, reference, ct);

    public Task SetReminderAsync(Guid executionId, string nodeId, DateTimeOffset at, byte[] request, CancellationToken ct = default)
        => inner.SetReminderAsync(executionId, nodeId, at, request, ct);

    public Task<IReadOnlyList<Reminder>> TakeRemindersAsync(DateTimeOffset now, TimeSpan lease, int limit, CancellationToken ct = default)
        => inner.TakeRemindersAsync(now, lease, limit, ct);

    public Task EndReminderAsync(Guid executionId, string nodeId, CancellationToken ct = default)
        => inner.EndReminderAsync(executionId, nodeId, ct);

    public Task<byte[]?> GetQuestionAsync(Guid executionId, string nodeId, CancellationToken ct = default) => inner.GetQuestionAsync(executionId, nodeId, ct);

    public Task<string?> GetTypeAsync(Guid executionId, string nodeId, CancellationToken ct = default) => inner.GetTypeAsync(executionId, nodeId, ct);

    public Task<PagedResult<OpenWait>> ListAsync(WaitFilter filter, Pagination pagination, CancellationToken ct = default) => inner.ListAsync(filter, pagination, ct);

    public Task<SignalResult> SignalAsync(Guid executionId, string nodeId, byte[] payload, Answerer by, DateTimeOffset at, bool? approved = null, CancellationToken ct = default)
        => Probe.TimeAsync("wait.signal", () => inner.SignalAsync(executionId, nodeId, payload, by, at, approved, ct));

    public Task<WaitOutcome?> SettleAsync(Guid executionId, string owner, string nodeId, bool timeOut, DateTimeOffset now, WaitStart? start = null, CancellationToken ct = default)
        => Probe.TimeAsync("wait.settle", () => inner.SettleAsync(executionId, owner, nodeId, timeOut, now, start, ct));

    public Task<bool> TryWakeAsync(Guid executionId, string owner, CancellationToken ct = default)
        => Probe.TimeAsync("wait.wake", () => inner.TryWakeAsync(executionId, owner, ct));

    public Task<bool> TryReturnAsync(Guid executionId, string owner, CancellationToken ct = default) => inner.TryReturnAsync(executionId, owner, ct);

    public Task<IReadOnlyList<Guid>> FindDueAsync(DateTimeOffset now, int limit, CancellationToken ct = default)
        => Probe.TimeAsync("wait.due", () => inner.FindDueAsync(now, limit, ct));

    public Task<IReadOnlyList<RunWait>> ListOpenAsync(Guid executionId, CancellationToken ct = default) => inner.ListOpenAsync(executionId, ct);
}
