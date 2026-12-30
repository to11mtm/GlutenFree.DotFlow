// <copyright file="IRunWaitStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Abstractions;

using Workflow.Persistence.Models;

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

    /// <summary>
    /// Says which type a wait has, before the run gets there. Needed before anybody can answer it, or the answer would be checked against
    /// no type. The wait itself says it again when it begins.
    /// </summary>
    /// <param name="executionId">The run.</param>
    /// <param name="nodeId">The node that will wait.</param>
    /// <param name="type">Its type.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>false</c> when the run has ended.</returns>
    Task<bool> AnnounceAsync(Guid executionId, string nodeId, string type, CancellationToken ct = default);

    /// <summary>
    /// Stores an approval before anybody is asked: its type, what it asks, and its own reference. A type and reference belong to one approval
    /// at a time, until its run ends. Doing it again for the same approval changes nothing, or what it asks.
    /// </summary>
    /// <param name="executionId">The run.</param>
    /// <param name="nodeId">The approval.</param>
    /// <param name="approval">What to store.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether it is stored, or who has the reference.</returns>
    Task<ApprovalClaim> OpenApprovalAsync(Guid executionId, string nodeId, NewApproval approval, CancellationToken ct = default);

    /// <summary>
    /// Takes a reference away from an approval. If that is still open, it ends as replaced. Nothing happens if it no longer has the reference.
    /// </summary>
    /// <param name="holder">Who has it.</param>
    /// <param name="type">The type.</param>
    /// <param name="reference">The reference.</param>
    /// <param name="by">The run that needs it.</param>
    /// <param name="at">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether an open approval ended by this; its run has to be told then.</returns>
    Task<bool> ReplaceApprovalAsync(ApprovalHolder holder, string type, string reference, Guid by, DateTimeOffset at, CancellationToken ct = default);

    /// <summary>Finds the approval that has a reference.</summary>
    /// <param name="type">The type.</param>
    /// <param name="reference">The reference, exactly.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The approval, whether it is open or not; <c>null</c> when there is none.</returns>
    Task<ApprovalHolder?> FindApprovalAsync(string type, string reference, CancellationToken ct = default);

    /// <summary>Says when to ask again, if there is no answer by then.</summary>
    /// <param name="executionId">The run.</param>
    /// <param name="nodeId">The approval.</param>
    /// <param name="at">When.</param>
    /// <param name="request">What to send then. Encrypt it: it can contain secrets.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    Task SetReminderAsync(Guid executionId, string nodeId, DateTimeOffset at, byte[] request, CancellationToken ct = default);

    /// <summary>Takes the reminders that are due, each for one caller. It has them until the lease is over; then they are due again.</summary>
    /// <param name="now">The time.</param>
    /// <param name="lease">How long they are the caller's.</param>
    /// <param name="limit">The most to take.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The reminders, of approvals that are still open.</returns>
    Task<IReadOnlyList<Reminder>> TakeRemindersAsync(DateTimeOffset now, TimeSpan lease, int limit, CancellationToken ct = default);

    /// <summary>Notes that a reminder is done with.</summary>
    /// <param name="executionId">The run.</param>
    /// <param name="nodeId">The approval.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    Task EndReminderAsync(Guid executionId, string nodeId, CancellationToken ct = default);

    /// <summary>Gets what an approval asks.</summary>
    /// <param name="executionId">The run.</param>
    /// <param name="nodeId">The node.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The question as it was stored; <c>null</c> for a plain wait, or one that isn't known.</returns>
    Task<byte[]?> GetQuestionAsync(Guid executionId, string nodeId, CancellationToken ct = default);

    /// <summary>Gets the type of a wait that the store knows of.</summary>
    /// <param name="executionId">The run.</param>
    /// <param name="nodeId">The node.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Its type; <c>null</c> when it has none, or isn't known.</returns>
    Task<string?> GetTypeAsync(Guid executionId, string nodeId, CancellationToken ct = default);

    /// <summary>
    /// Stores the answer to a wait, if the wait's type allows it as the type is now; both in one transaction. The first answer stays. At
    /// its address a wait can be answered before the run gets there, through the API only once the store knows of it.
    /// </summary>
    /// <param name="executionId">The run.</param>
    /// <param name="nodeId">The waiting node.</param>
    /// <param name="payload">The answer. Encrypt it: it can contain secrets.</param>
    /// <param name="by">Who answers, and in which way. It is kept with the answer.</param>
    /// <param name="at">When it came.</param>
    /// <param name="approved">Whether it is a yes. Only an approval keeps this, with its run, so that lists can show it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What became of it.</returns>
    Task<SignalResult> SignalAsync(Guid executionId, string nodeId, byte[] payload, Answerer by, DateTimeOffset at, bool? approved = null, CancellationToken ct = default);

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
    /// <param name="start">What the store should know about a wait that has begun, so that it can be listed; <c>null</c> when it was told before.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How it stands; <c>null</c> when <paramref name="owner"/> doesn't have the run.</returns>
    Task<WaitOutcome?> SettleAsync(Guid executionId, string owner, string nodeId, bool timeOut, DateTimeOffset now, WaitStart? start = null, CancellationToken ct = default);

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

    /// <summary>Lists the waits of all runs that have begun and aren't over, whether their run is parked or not.</summary>
    /// <param name="filter">Which ones.</param>
    /// <param name="pagination">Which page.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The waits, the longest waiting first.</returns>
    Task<PagedResult<OpenWait>> ListAsync(WaitFilter filter, Pagination pagination, CancellationToken ct = default);
}

/// <summary>An approval to store.</summary>
/// <param name="Type">Its type.</param>
/// <param name="Question">What it asks. Encrypt it: it can contain secrets.</param>
/// <param name="Reference">Its own reference, such as an order number; <c>null</c>: none.</param>
public sealed record NewApproval(string Type, byte[] Question, string? Reference = null);

/// <summary>An approval that has a reference.</summary>
/// <param name="ExecutionId">Its run.</param>
/// <param name="NodeId">The node.</param>
public sealed record ApprovalHolder(Guid ExecutionId, string NodeId);

/// <summary>What came of storing an approval.</summary>
/// <param name="Stored">Whether it is stored.</param>
/// <param name="Holder">Who has the reference; <c>null</c> although it isn't stored: the run has ended.</param>
public sealed record ApprovalClaim(bool Stored, ApprovalHolder? Holder = null);

/// <summary>A reminder that is due.</summary>
/// <param name="ExecutionId">The run.</param>
/// <param name="NodeId">The approval.</param>
/// <param name="Request">What to send, as it was stored.</param>
public sealed record Reminder(Guid ExecutionId, string NodeId, byte[] Request);

/// <summary>How a run's last approval ended, as it is kept with the run.</summary>
public static class ApprovalDecisions
{
    /// <summary>Somebody said yes.</summary>
    public const string Approved = "approved";

    /// <summary>Somebody said no.</summary>
    public const string Rejected = "rejected";

    /// <summary>Nobody answered in time.</summary>
    public const string TimedOut = "timedOut";

    /// <summary>Another run asked about the same.</summary>
    public const string Replaced = "replaced";
}

/// <summary>What a wait says about itself when it begins.</summary>
/// <param name="Since">When it began. The first one stays.</param>
/// <param name="Deadline">When it ends without an answer; <c>null</c>: never.</param>
/// <param name="Type">Its type; <c>null</c>: none.</param>
public sealed record WaitStart(DateTimeOffset Since, DateTimeOffset? Deadline, string? Type);

/// <summary>Which waits to list. Everything that is set must match.</summary>
/// <param name="ExecutionId">The run.</param>
/// <param name="WorkflowId">The workflow.</param>
/// <param name="Type">The type.</param>
/// <param name="CorrelationId">The run's correlation id.</param>
/// <param name="AnswerableBy">Only those that this caller of the API may answer now.</param>
/// <param name="Reference">An approval's own reference.</param>
public sealed record WaitFilter(
    Guid? ExecutionId = null,
    Guid? WorkflowId = null,
    string? Type = null,
    string? CorrelationId = null,
    Answerer? AnswerableBy = null,
    string? Reference = null);

/// <summary>A wait that has begun and isn't over.</summary>
/// <param name="ExecutionId">The run.</param>
/// <param name="WorkflowId">Its workflow.</param>
/// <param name="CorrelationId">The run's correlation id.</param>
/// <param name="NodeId">The waiting node.</param>
/// <param name="Type">The wait's type; <c>null</c>: none.</param>
/// <param name="Since">When it began.</param>
/// <param name="Deadline">When it ends without an answer; <c>null</c>: never.</param>
public sealed record OpenWait(
    Guid ExecutionId,
    Guid WorkflowId,
    string? CorrelationId,
    string NodeId,
    string? Type,
    DateTimeOffset Since,
    DateTimeOffset? Deadline)
{
    /// <summary>Gets what an approval asks, as it was stored; <c>null</c> for a plain wait.</summary>
    public byte[]? Question { get; init; }

    /// <summary>Gets an approval's own reference; <c>null</c>: none.</summary>
    public string? Reference { get; init; }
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

    /// <summary>The wait's type doesn't allow this answer. The wait stays open.</summary>
    NotAllowed,

    /// <summary>The run hasn't said that it waits there, so nobody knows who may answer. Only for answers through the API.</summary>
    NoWait,

    /// <summary>Another run asked about the same, and this approval ended by that.</summary>
    Replaced,
}

/// <summary>How a wait stands.</summary>
/// <param name="State">Whether it is over, and how.</param>
/// <param name="At">When it ended.</param>
/// <param name="Payload">The answer as it was stored.</param>
/// <param name="Since">Since when the run waits there, or was parked at it; <c>null</c> when it never was.</param>
/// <param name="AnsweredBy">Who answered (<see cref="Answerer.ToJson"/>); <c>null</c> when an older version of the server took the answer.</param>
public sealed record WaitOutcome(
    WaitState State, DateTimeOffset? At = null, byte[]? Payload = null, DateTimeOffset? Since = null, string? AnsweredBy = null)
{
    /// <summary>Gets the run that took its reference.</summary>
    public Guid? ReplacedBy { get; init; }
}

/// <summary>Whether a wait is over, and how.</summary>
public enum WaitState
{
    /// <summary>Neither answered nor timed out.</summary>
    Open,

    /// <summary>It has an answer.</summary>
    Answered,

    /// <summary>Its deadline passed without one.</summary>
    TimedOut,

    /// <summary>Another run took its reference.</summary>
    Replaced,
}
