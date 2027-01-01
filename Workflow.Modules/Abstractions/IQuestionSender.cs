// <copyright file="IQuestionSender.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Abstractions;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>Sends questions of approvals through the connections that an administrator has defined. A host that has connections registers it.</summary>
public interface IQuestionSender
{
    /// <summary>Says why a connection can't be used to ask.</summary>
    /// <param name="way">How to ask, such as <c>nats</c>.</param>
    /// <param name="connection">The connection's name.</param>
    /// <param name="workflowId">The workflow that asks.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The reason; <c>null</c> when it can.</returns>
    Task<string?> ProblemOfAsync(string way, string connection, Guid workflowId, CancellationToken cancellationToken = default);

    /// <summary>Sends a question, and waits until the broker has it for good.</summary>
    /// <param name="question">The question.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What went wrong, without secrets; <c>null</c>: it was taken.</returns>
    Task<string?> SendAsync(QuestionToSend question, CancellationToken cancellationToken = default);
}

/// <summary>A question to send.</summary>
/// <param name="Way">How to ask, such as <c>nats</c>.</param>
/// <param name="Connection">The connection's name.</param>
/// <param name="To">Where to, such as a subject or a queue.</param>
/// <param name="Id">The message's id, by which a broker can notice that it came twice.</param>
/// <param name="Body">What to send. It becomes JSON.</param>
/// <param name="ExecutionId">The run that asks. A connection can be limited to certain workflows.</param>
public sealed record QuestionToSend(string Way, string Connection, string To, string Id, object Body, Guid ExecutionId);
