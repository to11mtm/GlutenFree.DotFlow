// <copyright file="IMessageSources.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Abstractions;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>What has to be known about message sources to check a workflow. A host that keeps sources registers it.</summary>
public interface IMessageSources
{
    /// <summary>Says why a source can't start a workflow.</summary>
    /// <param name="source">The source's name.</param>
    /// <param name="workflowId">The workflow.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The reason; <c>null</c> when it can.</returns>
    Task<string?> ProblemOfAsync(string source, Guid workflowId, CancellationToken cancellationToken = default);
}
