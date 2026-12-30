// <copyright file="IWaitTypes.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Abstractions;

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

/// <summary>What has to be known about the types of waits to check a workflow. A host that keeps types registers it.</summary>
public interface IWaitTypes
{
    /// <summary>Looks types up, as they are now.</summary>
    /// <param name="ids">Their names.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>For each type that exists, whether a wait of it can be answered at its secret address.</returns>
    Task<IReadOnlyDictionary<string, bool>> FindAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default);
}
