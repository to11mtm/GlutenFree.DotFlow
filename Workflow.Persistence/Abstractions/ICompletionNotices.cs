// <copyright file="ICompletionNotices.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Abstractions;

using Workflow.Persistence.Models;

/// <summary>
/// The notices about ended runs that still have to be sent, and those that were. They are written by
/// <see cref="IExecutionHistoryRepository.EndExecutionAsync"/>, in the transaction of the end.
/// </summary>
public interface ICompletionNotices
{
    /// <summary>
    /// Takes notices that are due, oldest first, and counts an attempt for each. Nobody else gets them during the
    /// lease; after it they are due again, unless the attempt was reported.
    /// </summary>
    /// <param name="endpoint">The endpoint whose notices to take.</param>
    /// <param name="now">The time.</param>
    /// <param name="lease">How long the caller has to send and report them.</param>
    /// <param name="limit">The most to take.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The notices, each with its <c>Lease</c>.</returns>
    Task<IReadOnlyList<CompletionNotice>> TakeDueAsync(string endpoint, DateTimeOffset now, TimeSpan lease, int limit, CancellationToken ct = default);

    /// <summary>Records that the receiver confirmed a notice. Counts whoever reports it: delivered is delivered.</summary>
    /// <param name="id">The notice.</param>
    /// <param name="at">When.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    Task MarkDeliveredAsync(Guid id, DateTimeOffset at, CancellationToken ct = default);

    /// <summary>Records that an attempt failed. Ignored when the attempt's lease is no longer the current one.</summary>
    /// <param name="notice">The notice as it was taken.</param>
    /// <param name="error">Why.</param>
    /// <param name="nextAttempt">When to try again; <c>null</c> gives up.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    Task MarkFailedAsync(CompletionNotice notice, string error, DateTimeOffset? nextAttempt, CancellationToken ct = default);

    /// <summary>Makes a notice that wasn't delivered due now, and starts its attempts anew.</summary>
    /// <param name="id">The notice.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>false</c> when it was delivered; <c>null</c> when there is none with this id.</returns>
    Task<bool?> RetryAsync(Guid id, DateTimeOffset now, CancellationToken ct = default);

    /// <summary>Lists notices, newest first.</summary>
    /// <param name="state">Only those in this state.</param>
    /// <param name="endpoint">Only those to this endpoint.</param>
    /// <param name="pagination">The page.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The page.</returns>
    Task<PagedResult<CompletionNotice>> ListAsync(CompletionNoticeState? state, string? endpoint, Pagination pagination, CancellationToken ct = default);
}
