// <copyright file="IRunWaitStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Abstractions;

/// <summary>
/// The waits of runs, their answers, and the runs that are parked: stored with nothing but waits left, and executing
/// nowhere (docs/architecture/plans/14-durable-wait.md).
/// </summary>
/// <remarks>
/// <para>
/// A parked run is an <see cref="IExecutionOwnershipStore"/> row with the owner <see cref="ParkedOwner"/>, and its history
/// record says <c>Waiting</c>. Each method is one transaction, and all of them lock the run's history record first, as
/// ending a run does. So an answer either comes before a run is parked, which then isn't parked, or finds it parked;
/// and a wait ends in one way only, by its answer or by its deadline.
/// </para>
/// <para>
/// Ending a run (<see cref="IExecutionHistoryRepository.EndExecutionAsync"/>) deletes its waits, and its ownership row if it
/// is parked.
/// </para>
/// </remarks>
public interface IRunWaitStore
{
    /// <summary>The owner of a parked run's ownership row. No node has this name.</summary>
    public const string ParkedOwner = "waiting";

    /// <summary>
    /// Parks a running run. Calling it again after an answer that got lost gives the same result.
    /// </summary>
    /// <param name="run">The run with its last checkpoint and its open waits.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether it is parked now, or why not.</returns>
    Task<ParkResult> TryParkAsync(ParkedRun run, CancellationToken ct = default);

    /// <summary>Stores the answer to a wait, also when the run hasn't reached the wait yet. The first answer stays.</summary>
    /// <param name="executionId">The run.</param>
    /// <param name="nodeId">The waiting node.</param>
    /// <param name="payload">The answer. Encrypt it: it can contain secrets.</param>
    /// <param name="at">When it came.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What became of it.</returns>
    Task<SignalResult> SignalAsync(Guid executionId, string nodeId, byte[] payload, DateTimeOffset at, CancellationToken ct = default);

    /// <summary>
    /// Asks how a wait ended. With <paramref name="timeOut"/> a wait without an answer ends now, and an answer that
    /// comes later is refused. Asking again gives the same result. Once a wait is over, the run can't be put back any more
    /// (<see cref="TryReturnAsync"/>), because its next step can start.
    /// </summary>
    /// <param name="executionId">The run.</param>
    /// <param name="owner">The node that runs it.</param>
    /// <param name="nodeId">The waiting node.</param>
    /// <param name="timeOut">Whether the deadline has passed.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How it stands; <c>null</c> when <paramref name="owner"/> doesn't have the run.</returns>
    Task<WaitOutcome?> SettleAsync(Guid executionId, string owner, string nodeId, bool timeOut, DateTimeOffset now, CancellationToken ct = default);

    /// <summary>
    /// Takes a parked run to continue it. Of many callers one gets it. Until <see cref="SettleAsync"/> says that a wait is over, the run
    /// counts as just taken (<see cref="ExecutionOwnership.JustTaken"/>).
    /// </summary>
    /// <param name="executionId">The run.</param>
    /// <param name="owner">The node that will run it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether the caller has it.</returns>
    Task<bool> TryWakeAsync(Guid executionId, string owner, CancellationToken ct = default);

    /// <summary>
    /// Puts a run back that <see cref="TryWakeAsync"/> gave to a node, as it was parked, if it was just taken. For a wake that went
    /// wrong, or whose node died, before anything ran: the run is woken again later.
    /// </summary>
    /// <param name="executionId">The run.</param>
    /// <param name="owner">The node that took it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>false</c> when the node doesn't have it, or may have begun a step.</returns>
    Task<bool> TryReturnAsync(Guid executionId, string owner, CancellationToken ct = default);

    /// <summary>Lists the parked runs that can go on: one of their waits has an answer, or its deadline has passed.</summary>
    /// <param name="now">The time.</param>
    /// <param name="limit">The most runs to return.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The runs, the longest overdue first.</returns>
    Task<IReadOnlyList<Guid>> FindDueAsync(DateTimeOffset now, int limit, CancellationToken ct = default);

    /// <summary>Lists what a parked run waits for.</summary>
    /// <param name="executionId">The run.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Its waits that aren't over, the next deadline first; none when the run isn't parked.</returns>
    Task<IReadOnlyList<RunWait>> ListOpenAsync(Guid executionId, CancellationToken ct = default);
}

/// <summary>A wait of a parked run.</summary>
/// <param name="NodeId">The waiting node.</param>
/// <param name="Since">Since when the run is parked at it.</param>
/// <param name="Deadline">When it ends without an answer; <c>null</c>: never.</param>
public sealed record RunWait(string NodeId, DateTimeOffset Since, DateTimeOffset? Deadline);

/// <summary>A run to park.</summary>
/// <param name="ExecutionId">The run.</param>
/// <param name="Owner">The node that runs it now.</param>
/// <param name="Sequence">The checkpoint's sequence.</param>
/// <param name="Checkpoint">The encrypted checkpoint to continue from.</param>
/// <param name="Waits">The nodes that wait, with their deadlines (<c>null</c>: none).</param>
/// <param name="At">When they started to wait.</param>
public sealed record ParkedRun(
    Guid ExecutionId,
    string Owner,
    long Sequence,
    byte[] Checkpoint,
    IReadOnlyDictionary<string, DateTimeOffset?> Waits,
    DateTimeOffset At);

/// <summary>What came of parking a run.</summary>
public enum ParkResult
{
    /// <summary>It is parked: stop executing it.</summary>
    Parked,

    /// <summary>One of its waits is already over: go on.</summary>
    WaitOver,

    /// <summary>The caller doesn't have the run any more, or it has ended: stop without writing anything.</summary>
    NotOwned,
}

/// <summary>What became of an answer.</summary>
public enum SignalResult
{
    /// <summary>Stored; the run is executing somewhere and has to be told.</summary>
    Stored,

    /// <summary>Stored; the run is parked and can be woken.</summary>
    StoredForParked,

    /// <summary>There already is an answer, which stays.</summary>
    AlreadyAnswered,

    /// <summary>The deadline was faster.</summary>
    TimedOut,

    /// <summary>There is no such run, or it has ended.</summary>
    RunOver,
}

/// <summary>How a wait stands.</summary>
/// <param name="State">Whether it is over, and how.</param>
/// <param name="At">When it ended.</param>
/// <param name="Payload">The answer as it was stored.</param>
/// <param name="Since">Since when the run is or was parked at it; <c>null</c> when it never was.</param>
public sealed record WaitOutcome(WaitState State, DateTimeOffset? At = null, byte[]? Payload = null, DateTimeOffset? Since = null);

/// <summary>Whether a wait is over, and how.</summary>
public enum WaitState
{
    /// <summary>Neither answered nor timed out.</summary>
    Open,

    /// <summary>It has an answer.</summary>
    Answered,

    /// <summary>Its deadline passed without one.</summary>
    TimedOut,
}
