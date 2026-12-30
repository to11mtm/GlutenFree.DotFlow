// <copyright file="IRunWaits.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Services;

using Workflow.Engine.Models;
using Workflow.Persistence.Abstractions;

/// <summary>The waits of one execution, as its executor sees them.</summary>
public interface IRunWaits
{
    /// <summary>
    /// Asks how a wait ended. With <paramref name="timeOut"/> a wait without an answer ends now. Asking again gives the
    /// same result.
    /// </summary>
    /// <param name="nodeId">The waiting node.</param>
    /// <param name="timeOut">Whether its deadline has passed.</param>
    /// <param name="start">What the store should know about a wait that has begun; <c>null</c> once it was told.</param>
    /// <param name="cancellationToken">Cancels the question.</param>
    /// <returns>How it stands, with the answer as JSON; <c>null</c> when this node no longer owns the execution.</returns>
    /// <exception cref="UnreadableAnswerException">There is an answer, but it can't be read.</exception>
    Task<WaitOutcome?> SettleAsync(string nodeId, bool timeOut, WaitStart? start = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Parks the execution: stores it and gives it up in one step. Calling it again with the same checkpoint gives the
    /// same result.
    /// </summary>
    /// <param name="checkpoint">The checkpoint to go on from, with the open waits.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Whether it is parked now, or why not.</returns>
    /// <exception cref="Serialization.WireSerializationException">The checkpoint holds a value that can't be stored; the message names it.</exception>
    Task<ParkResult> ParkAsync(ExecutionCheckpoint checkpoint, CancellationToken cancellationToken = default);
}

/// <summary>Thrown for an answer that can't be decrypted. Asking again wouldn't help.</summary>
public sealed class UnreadableAnswerException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="UnreadableAnswerException"/> class.</summary>
    /// <param name="inner">Why it can't be read.</param>
    public UnreadableAnswerException(Exception inner)
        : base("The answer to this wait can't be decrypted. Were the server's Data Protection keys replaced?", inner)
    {
    }
}
