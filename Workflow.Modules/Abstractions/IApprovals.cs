// <copyright file="IApprovals.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Abstractions;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

/// <summary>Opens approvals, so that they can be answered. A host that takes answers registers it.</summary>
public interface IApprovals
{
    /// <summary>
    /// Stores what an approval asks, and its type. This comes before anybody is asked, so that even the earliest answer finds it. Doing it
    /// again, because the server died in between, changes nothing.
    /// </summary>
    /// <param name="executionId">The run.</param>
    /// <param name="nodeId">The approval.</param>
    /// <param name="type">Its type.</param>
    /// <param name="question">What it asks.</param>
    /// <param name="reference">Its own reference, such as an order number; <c>null</c>: only the one that DotFlow gives it.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The address for the answer; <c>null</c> when the type takes none there, or the server doesn't know its own address.</returns>
    /// <exception cref="InvalidOperationException">It can't be opened; the message says why.</exception>
    Task<string?> OpenAsync(Guid executionId, string nodeId, string type, ApprovalQuestion question, string? reference = null, CancellationToken cancellationToken = default);

    /// <summary>Asks once more at a time, if there is no answer by then. The host sends it with <c>ApprovalModule.AskAgainAsync</c>.</summary>
    /// <param name="executionId">The run.</param>
    /// <param name="nodeId">The approval.</param>
    /// <param name="at">When.</param>
    /// <param name="request">What to send: the settings of an HTTP request, or the question with its connection.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task.</returns>
    Task RemindAsync(Guid executionId, string nodeId, DateTimeOffset at, IReadOnlyDictionary<string, object?> request, CancellationToken cancellationToken = default);
}

/// <summary>What an approval asks.</summary>
/// <param name="Text">A sentence.</param>
/// <param name="Values">What is to be judged; <c>null</c>: nothing but the sentence.</param>
public sealed record ApprovalQuestion(string Text, object? Values);
