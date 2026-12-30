// <copyright file="SqlServerRunWaitStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Repositories;

using LinqToDB;
using LinqToDB.Async;
using LinqToDB.DataProvider.SqlServer;
using LinqToDB.Linq;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.SqlServer.Data;
using Workflow.Persistence.SqlServer.Data.Entities;

/// <summary>SQL Server <see cref="IRunWaitStore"/>.</summary>
/// <remarks>
/// Every method that writes locks the run's <c>executions</c> row first and only then touches others, as ending a run does, so they
/// can't block each other for good. Leaving a method without a commit undoes everything it did.
/// </remarks>
public sealed class SqlServerRunWaitStore : IRunWaitStore
{
    private const string Running = nameof(ExecutionState.Running);
    private const string Waiting = nameof(ExecutionState.Waiting);

    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="SqlServerRunWaitStore"/> class.</summary>
    /// <param name="factory">The data connection factory.</param>
    public SqlServerRunWaitStore(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public async Task<ParkResult> TryParkAsync(ParkedRun run, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.Waits.Count == 0)
        {
            throw new ArgumentException("A run without a wait would never be woken.", nameof(run));
        }

        foreach (var node in run.Waits.Keys)
        {
            KeyText.Require(node, "node id");
        }

        var id = run.ExecutionId;
        return await _factory.RunAsync(
            async db =>
            {
                await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
                var state = await LockRunAsync(db, id, ct).ConfigureAwait(false);
                if (state == Waiting)
                {
                    // Parked by this very call before, whose answer got lost?
                    return await db.ExecutionOwners
                        .AnyAsync(o => o.ExecutionId == id && o.Owner == IRunWaitStore.ParkedOwner && o.Sequence == run.Sequence, token: ct)
                        .ConfigureAwait(false)
                        ? ParkResult.Parked
                        : ParkResult.NotOwned;
                }

                if (state != Running)
                {
                    return ParkResult.NotOwned;
                }

                if (await db.ExecutionOwners
                    .Where(o => o.ExecutionId == id && o.Owner == run.Owner && o.Sequence < run.Sequence)
                    .Set(o => o.Owner, IRunWaitStore.ParkedOwner)
                    .Set(o => o.Checkpoint, run.Checkpoint)
                    .Set(o => o.Sequence, run.Sequence)
                    .Set(o => o.JustTaken, false)
                    .Set(o => o.UpdatedAt, () => SqlServerFunctions.Clock())
                    .UpdateAsync(token: ct)
                    .ConfigureAwait(false) == 0)
                {
                    return ParkResult.NotOwned;
                }

                // The waits of an earlier stop are over, and must not wake the run again.
                await db.RunWaits.Where(w => w.ExecutionId == id).Set(w => w.Open, false).UpdateAsync(token: ct).ConfigureAwait(false);
                var since = run.At.ToUniversalTime();
                foreach (var (node, end) in run.Waits)
                {
                    var deadline = end?.ToUniversalTime();
                    if (!await ChangeOrAddAsync(
                        db,
                        new RunWaitEntity { ExecutionId = id, NodeId = node, Open = true, Since = since, Deadline = deadline },
                        wait => wait.Set(w => w.Open, true).Set(w => w.Since, w => w.Since ?? since).Set(w => w.Deadline, deadline),
                        ct).ConfigureAwait(false))
                    {
                        return ParkResult.WaitOver;
                    }
                }

                await SetStateAsync(db, id, Waiting, ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return ParkResult.Parked;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> AnnounceAsync(Guid executionId, string nodeId, string type, byte[]? question = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(type);
        KeyText.Require(nodeId, "node id");
        var id = executionId;
        return await _factory.RunAsync<bool>(
            async db =>
            {
                await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
                if (IsOver(await LockRunAsync(db, id, ct).ConfigureAwait(false)))
                {
                    return false;
                }

                // A wait that is over by now stays as it is.
                await ChangeOrAddAsync(db, new RunWaitEntity { ExecutionId = id, NodeId = nodeId, WaitType = type, Question = question }, wait => wait.Set(w => w.WaitType, type).Set(w => w.Question, question), ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return true;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<string?> GetTypeAsync(Guid executionId, string nodeId, CancellationToken ct = default)
    {
        var id = executionId;
        return await _factory.RunAsync(db => db.RunWaits.Where(w => w.ExecutionId == id && w.NodeId == nodeId).Select(w => w.WaitType).FirstOrDefaultAsync(token: ct), ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<byte[]?> GetQuestionAsync(Guid executionId, string nodeId, CancellationToken ct = default)
    {
        var id = executionId;
        return await _factory.RunAsync(db => db.RunWaits.Where(w => w.ExecutionId == id && w.NodeId == nodeId).Select(w => w.Question).FirstOrDefaultAsync(token: ct), ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<SignalResult> SignalAsync(Guid executionId, string nodeId, byte[] payload, Answerer by, DateTimeOffset at, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(by);
        KeyText.Require(nodeId, "node id");
        var id = executionId;
        var time = at.ToUniversalTime();
        var answeredBy = by.ToJson();
        return await _factory.RunAsync(
            async db =>
            {
                await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
                var state = await LockRunAsync(db, id, ct).ConfigureAwait(false);
                if (IsOver(state))
                {
                    return SignalResult.RunOver;
                }

                var known = await db.RunWaits.Where(w => w.ExecutionId == id && w.NodeId == nodeId).Select(w => new { w.WaitType }).FirstOrDefaultAsync(token: ct).ConfigureAwait(false);
                if (known is null && by.Way != WaitWays.Address)
                {
                    return SignalResult.NoWait;
                }

                // Before anything else about the wait is said. The type can't change until this is stored.
                var type = known?.WaitType is { } name ? await SqlServerWaitTypeStore.ReadAsync(db, name, ct).ConfigureAwait(false) : null;
                if (WaitRule.Check(known?.WaitType, type, by) is not null)
                {
                    return SignalResult.NotAllowed;
                }

                if (!await ChangeOrAddAsync(
                    db,
                    new RunWaitEntity { ExecutionId = id, NodeId = nodeId, AnsweredAt = time, Payload = payload, AnsweredBy = answeredBy },
                    wait => wait.Set(w => w.AnsweredAt, time).Set(w => w.Payload, payload).Set(w => w.AnsweredBy, answeredBy),
                    ct).ConfigureAwait(false))
                {
                    return (await ReadAsync(db, id, nodeId, ct).ConfigureAwait(false)).State == WaitState.TimedOut
                        ? SignalResult.TimedOut
                        : SignalResult.AlreadyAnswered;
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
                return state == Waiting ? SignalResult.StoredForParked : SignalResult.Stored;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<WaitOutcome?> SettleAsync(Guid executionId, string owner, string nodeId, bool timeOut, DateTimeOffset now, WaitStart? start = null, CancellationToken ct = default)
    {
        KeyText.Require(nodeId, "node id");
        var id = executionId;
        return await _factory.RunAsync(
            async db =>
            {
                await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
                await LockRunAsync(db, id, ct).ConfigureAwait(false);

                // Changes nothing, but locks the row: a claim doesn't lock the run, and must not come in between.
                if (await db.ExecutionOwners
                    .Where(o => o.ExecutionId == id && o.Owner == owner)
                    .Set(o => o.Owner, o => o.Owner)
                    .UpdateAsync(token: ct)
                    .ConfigureAwait(false) == 0)
                {
                    return null;
                }

                if (start is not null)
                {
                    var (since, deadline, type) = (start.Since.ToUniversalTime(), start.Deadline?.ToUniversalTime(), start.Type);
                    await ChangeOrAddAsync(
                        db,
                        new RunWaitEntity { ExecutionId = id, NodeId = nodeId, Since = since, Deadline = deadline, WaitType = type },
                        wait => wait.Set(w => w.Since, w => w.Since ?? since).Set(w => w.Deadline, deadline).Set(w => w.WaitType, type),
                        ct).ConfigureAwait(false);
                }

                if (timeOut)
                {
                    var time = now.ToUniversalTime();
                    await ChangeOrAddAsync(
                        db,
                        new RunWaitEntity { ExecutionId = id, NodeId = nodeId, TimedOutAt = time },
                        wait => wait.Set(w => w.TimedOutAt, time),
                        ct).ConfigureAwait(false);
                }

                var outcome = await ReadAsync(db, id, nodeId, ct).ConfigureAwait(false);
                if (outcome.State != WaitState.Open)
                {
                    // From here on the caller can start steps, so the run can't be put back any more.
                    await db.ExecutionOwners
                        .Where(o => o.ExecutionId == id && o.JustTaken)
                        .Set(o => o.JustTaken, false)
                        .UpdateAsync(token: ct)
                        .ConfigureAwait(false);
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
                return outcome;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> TryWakeAsync(Guid executionId, string owner, CancellationToken ct = default)
    {
        var id = executionId;
        return await _factory.RunAsync(
            async db =>
            {
                await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
                if (await LockRunAsync(db, id, ct).ConfigureAwait(false) != Waiting
                    || await db.ExecutionOwners
                        .Where(o => o.ExecutionId == id && o.Owner == IRunWaitStore.ParkedOwner)
                        .Set(o => o.Owner, owner)
                        .Set(o => o.JustTaken, true)
                        .Set(o => o.UpdatedAt, () => SqlServerFunctions.Clock())
                        .UpdateAsync(token: ct)
                        .ConfigureAwait(false) == 0)
                {
                    return false;
                }

                await SetStateAsync(db, id, Running, ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return true;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> TryReturnAsync(Guid executionId, string owner, CancellationToken ct = default)
    {
        var id = executionId;
        return await _factory.RunAsync(
            async db =>
            {
                await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
                if (await LockRunAsync(db, id, ct).ConfigureAwait(false) != Running
                    || await db.ExecutionOwners
                        .Where(o => o.ExecutionId == id && o.Owner == owner && o.JustTaken)
                        .Set(o => o.Owner, IRunWaitStore.ParkedOwner)
                        .Set(o => o.JustTaken, false)
                        .Set(o => o.UpdatedAt, () => SqlServerFunctions.Clock())
                        .UpdateAsync(token: ct)
                        .ConfigureAwait(false) == 0)
                {
                    return false;
                }

                await SetStateAsync(db, id, Waiting, ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return true;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<Guid>> FindDueAsync(DateTimeOffset now, int limit, CancellationToken ct = default)
    {
        var time = now.ToUniversalTime();
        return await _factory.RunAsync(
            db => db.RunWaits
                .Join(db.ExecutionOwners, w => w.ExecutionId, o => o.ExecutionId, (w, o) => new { Wait = w, o.Owner })
                .Where(x => x.Owner == IRunWaitStore.ParkedOwner && x.Wait.Open && (x.Wait.AnsweredAt != null || x.Wait.Deadline <= time))
                .GroupBy(x => x.Wait.ExecutionId)
                .OrderBy(g => g.Min(x => x.Wait.AnsweredAt ?? x.Wait.Deadline))
                .Select(g => g.Key)
                .Take(limit)
                .ToListAsync(token: ct),
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RunWait>> ListOpenAsync(Guid executionId, CancellationToken ct = default)
    {
        var id = executionId;
        return await _factory.RunAsync(
            async db =>
            {
                var waits = await db.RunWaits
                    .Join(db.ExecutionOwners, w => w.ExecutionId, o => o.ExecutionId, (w, o) => new { Wait = w, o.Owner })
                    .Where(x => x.Wait.ExecutionId == id && x.Owner == IRunWaitStore.ParkedOwner && x.Wait.Open && x.Wait.AnsweredAt == null && x.Wait.TimedOutAt == null)
                    .Select(x => x.Wait)
                    .ToListAsync(token: ct)
                    .ConfigureAwait(false);
                return waits
                    .Select(w => new RunWait(w.NodeId, w.Since!.Value, w.Deadline))
                    .OrderBy(w => w.Deadline ?? DateTimeOffset.MaxValue)
                    .ThenBy(w => w.NodeId, StringComparer.Ordinal)
                    .ToList();
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<PagedResult<OpenWait>> ListAsync(WaitFilter filter, Pagination pagination, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(pagination);
        if ((filter.Type is { } t && !KeyText.IsPossible(t)) || (filter.CorrelationId is { } reference && !KeyText.IsPossible(reference)))
        {
            return new PagedResult<OpenWait>(Array.Empty<OpenWait>(), 0, pagination.Page, pagination.PageSize);
        }

        return await _factory.RunAsync<PagedResult<OpenWait>>(
            async db =>
            {
                var query = db.RunWaits
                    .Where(w => w.Since != null && w.AnsweredAt == null && w.TimedOutAt == null)
                    .Join(db.Executions, w => w.ExecutionId, e => e.Id, (w, e) => new { Wait = w, e.WorkflowId, e.CorrelationId });
                if (filter.ExecutionId is { } execution)
                {
                    var id = execution;
                    query = query.Where(x => x.Wait.ExecutionId == id);
                }

                if (filter.WorkflowId is { } workflow)
                {
                    var id = workflow;
                    query = query.Where(x => x.WorkflowId == id);
                }

                if (filter.Type is { } type)
                {
                    query = query.Where(x => x.Wait.WaitType == type);
                }

                if (filter.CorrelationId is { } correlationId)
                {
                    query = query.Where(x => x.CorrelationId == correlationId);
                }

                if (filter.AnswerableBy is { } by)
                {
                    // WaitRule.Check as a query.
                    var serverWide = WaitRule.IsServerWide(by);
                    var caller = by.SignInIsOff || (by.Caller is { } c && !KeyText.IsPossible(c)) ? null : by.Caller;
                    var roles = by.SignInIsOff ? Array.Empty<string>() : by.Roles.Where(KeyText.IsPossible).ToArray();
                    query = query.Where(x =>
                        (x.Wait.WaitType == null && serverWide)
                        || (db.WaitTypeWays.Any(w => w.WaitType == x.Wait.WaitType && w.Way == by.Way)
                            && (db.WaitTypeResponders.Any(r => r.WaitType == x.Wait.WaitType
                                    && ((r.Kind == WaitResponderKinds.Role && roles.Contains(r.Value)) || (r.Kind == WaitResponderKinds.Caller && r.Value == caller)))
                                || (serverWide && !db.WaitTypeResponders.Any(r => r.WaitType == x.Wait.WaitType)))));
                }

                var total = await query.CountAsync(token: ct).ConfigureAwait(false);
                var rows = await query
                    .OrderBy(x => x.Wait.Since)
                    .ThenBy(x => x.Wait.ExecutionId)
                    .ThenBy(x => x.Wait.NodeId)
                    .Skip(pagination.Skip)
                    .Take(pagination.PageSize)
                    .Select(x => new { x.Wait.ExecutionId, x.WorkflowId, x.CorrelationId, x.Wait.NodeId, x.Wait.WaitType, x.Wait.Since, x.Wait.Deadline, x.Wait.Question })
                    .ToListAsync(token: ct)
                    .ConfigureAwait(false);
                var waits = rows
                    .Select(x => new OpenWait(x.ExecutionId, x.WorkflowId, x.CorrelationId, x.NodeId, x.WaitType, x.Since!.Value, x.Deadline) { Question = x.Question })
                    .ToList();
                return new PagedResult<OpenWait>(waits, total, pagination.Page, pagination.PageSize);
            },
            ct).ConfigureAwait(false);
    }

    private static bool IsOver(string? state)
        => state is null or nameof(ExecutionState.Completed) or nameof(ExecutionState.Failed) or nameof(ExecutionState.Cancelled);

    // The state of the run; null when there is none.
    private static Task<string?> LockRunAsync(WorkflowDataConnection db, Guid id, CancellationToken ct)
        => db.Executions
            .AsSqlServer()
            .WithRowLock()
            .WithUpdLock()
            .Where(e => e.Id == id)
            .Select(e => (string?)e.State)
            .FirstOrDefaultAsync(token: ct);

    private static Task<int> SetStateAsync(WorkflowDataConnection db, Guid id, string state, CancellationToken ct)
        => db.Executions.Where(e => e.Id == id).Set(e => e.State, state).UpdateAsync(token: ct);

    // Changes the wait unless it is over, or adds it when there is none; false: it is over. linq2db has no upsert
    // with a condition, so these are two statements. The caller has locked the run, so nobody gets in between.
    private static async Task<bool> ChangeOrAddAsync(
        WorkflowDataConnection db,
        RunWaitEntity wait,
        Func<IQueryable<RunWaitEntity>, IUpdatable<RunWaitEntity>> change,
        CancellationToken ct)
    {
        var notOver = db.RunWaits.Where(w =>
            w.ExecutionId == wait.ExecutionId && w.NodeId == wait.NodeId && w.AnsweredAt == null && w.TimedOutAt == null);
        return await change(notOver).UpdateAsync(token: ct).ConfigureAwait(false) == 1
            || await db.RunWaits
                .Merge(MergeHint.OneAtATime)
                .Using(db.SelectQuery(() => new RunWaitEntity
                {
                    ExecutionId = wait.ExecutionId,
                    NodeId = wait.NodeId,
                    Open = wait.Open,
                    Since = wait.Since,
                    Deadline = wait.Deadline,
                    AnsweredAt = wait.AnsweredAt,
                    Payload = wait.Payload,
                    TimedOutAt = wait.TimedOutAt,
                    WaitType = wait.WaitType,
                    Question = wait.Question,
                    AnsweredBy = wait.AnsweredBy,
                }))
                .OnTargetKey()
                .InsertWhenNotMatched()
                .MergeAsync(ct)
                .ConfigureAwait(false) == 1;
    }

    private static async Task<WaitOutcome> ReadAsync(WorkflowDataConnection db, Guid id, string nodeId, CancellationToken ct)
    {
        var wait = await db.RunWaits.FirstOrDefaultAsync(w => w.ExecutionId == id && w.NodeId == nodeId, token: ct).ConfigureAwait(false);
        var since = wait?.Since;
        return wait switch
        {
            { AnsweredAt: { } answered } => new WaitOutcome(WaitState.Answered, answered, wait.Payload, since, wait.AnsweredBy),
            { TimedOutAt: { } timedOut } => new WaitOutcome(WaitState.TimedOut, timedOut, Since: since),
            _ => new WaitOutcome(WaitState.Open, Since: since),
        };
    }
}
