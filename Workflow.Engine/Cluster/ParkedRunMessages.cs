// <copyright file="ParkedRunMessages.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

using Akka.Actor;
using Akka.Event;
using Workflow.Core.Models;
using Workflow.Engine.Messages;

/// <summary>
/// From an executor to its parent: the run is parked in the store and this node doesn't own it any more. The executor
/// sends back what it still gets, until <see cref="StopParked"/>.
/// </summary>
/// <param name="ExecutionId">The execution.</param>
public sealed record ExecutionParked(Guid ExecutionId) : INoSerializationVerificationNeeded;

/// <summary>
/// The parent's answer to <see cref="ExecutionParked"/>. A message and not a stop, so that the executor first sends back
/// what reached it before.
/// </summary>
public sealed class StopParked : INoSerializationVerificationNeeded
{
    /// <summary>The one instance.</summary>
    public static readonly StopParked Instance = new();

    private StopParked()
    {
    }
}

/// <summary>A parked run was cancelled in the store. No executor is there to say so, so whoever gets this tells live viewers.</summary>
/// <param name="ExecutionId">The execution.</param>
/// <param name="Reason">Why, or by whom.</param>
/// <param name="At">When.</param>
public sealed record ParkedRunCancelled(Guid ExecutionId, string Reason, DateTimeOffset At) : INoSerializationVerificationNeeded
{
    /// <summary>Publishes the events that a run which was executing would have published.</summary>
    /// <param name="stream">The event stream.</param>
    public void Publish(EventStream stream)
    {
        stream.Publish(new ExecutionStateChanged(this.ExecutionId, ExecutionState.Waiting, ExecutionState.Cancelled, this.At));
        stream.Publish(new WorkflowFailed(
            this.ExecutionId,
            new OperationCanceledException(this.Reason),
            TimeSpan.Zero,
            LanguageExt.Option<LanguageExt.HashMap<string, object?>>.None) { Cancelled = true });
    }
}
