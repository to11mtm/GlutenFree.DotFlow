// <copyright file="ISignalAddresses.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Abstractions;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Makes the addresses at which other systems answer a wait. A host that takes answers registers it.
/// </summary>
public interface ISignalAddresses
{
    /// <summary>
    /// What every token starts with. An address is a secret, and this is how it is recognized and hidden wherever it turns up,
    /// also after another server continued the run.
    /// </summary>
    public const string TokenPrefix = "dfsignal1_";

    /// <summary>Makes the address that answers one wait of one run. It can be used before the run gets to the wait.</summary>
    /// <param name="executionId">The run.</param>
    /// <param name="waitNodeId">The waiting node.</param>
    /// <param name="waitType">
    /// The wait's type (<see cref="ModuleExecutionContext.WaitTypes"/>); <c>null</c>: none. It is stored before the address exists, so that
    /// even the earliest answer is checked against it.
    /// </param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The address.</returns>
    /// <exception cref="InvalidOperationException">This server isn't set up for answers, or the run has ended; the message says so.</exception>
    Task<string> CreateAsync(Guid executionId, string waitNodeId, string? waitType, CancellationToken cancellationToken = default);
}
