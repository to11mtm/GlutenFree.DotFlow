// <copyright file="ISignalAddresses.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Abstractions;

using System;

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
    /// <returns>The address.</returns>
    /// <exception cref="InvalidOperationException">This server isn't set up for answers; the message says what is missing.</exception>
    string Create(Guid executionId, string waitNodeId);
}
