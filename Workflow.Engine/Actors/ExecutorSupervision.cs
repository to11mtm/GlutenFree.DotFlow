// <copyright file="ExecutorSupervision.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Actors;

using System;
using Akka.Actor;
using Akka.Event;
using Workflow.Engine.Messages;

/// <summary>
/// The supervision of <c>WorkflowExecutor</c> children, shared by the <see cref="WorkflowSupervisor"/>
/// and the clustered execution entity so both treat a failing executor the same way.
/// </summary>
public static class ExecutorSupervision
{
    /// <summary>Creates the strategy: restart on transient failures, stop on invalid ones, escalate the rest.</summary>
    /// <param name="log">The supervising actor's log.</param>
    /// <param name="context">The supervising actor's context (its <c>Sender</c> is the failed child).</param>
    /// <returns>The strategy.</returns>
    public static SupervisorStrategy Create(ILoggingAdapter log, IActorContext context)
    {
        return new OneForOneStrategy(
            maxNrOfRetries: 3,
            withinTimeRange: TimeSpan.FromMinutes(1),
            localOnlyDecider: ex =>
            {
                // Helper to publish a supervision event to the EventStream for observability~ 📡
                void PublishSupervisionEvent(string directive)
                {
                    var supervisionEvent = new SupervisionEvent(
                        ActorPath: context.Sender.Path.ToString(),
                        ExceptionType: ex.GetType().Name,
                        ExceptionMessage: ex.Message,
                        Directive: directive,
                        Timestamp: DateTimeOffset.UtcNow,
                        ExecutionId: LanguageExt.Option<Guid>.None);
                    context.System.EventStream.Publish(supervisionEvent);
                }

                switch (ex)
                {
                    // Transient failures - restart the actor
                    case TimeoutException:
                    case System.IO.IOException:
                        log.Warning(
                            "⚠️ Transient failure in workflow executor: {ErrorType}. Restarting...",
                            ex.GetType().Name);
                        PublishSupervisionEvent("Restart");
                        return Directive.Restart;

                    // Critical failures - stop the actor
                    case InvalidOperationException:
                    case ArgumentException:
                        log.Error(
                            ex,
                            "❌ Critical failure in workflow executor: {ErrorType}. Stopping actor.",
                            ex.GetType().Name);
                        PublishSupervisionEvent("Stop");
                        return Directive.Stop;

                    // Unknown failures - escalate to parent
                    default:
                        log.Error(
                            ex,
                            "🔥 Unknown failure in workflow executor: {ErrorType}. Escalating...",
                            ex.GetType().Name);
                        PublishSupervisionEvent("Escalate");
                        return Directive.Escalate;
                }
            });
    }
}
