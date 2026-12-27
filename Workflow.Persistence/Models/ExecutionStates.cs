// <copyright file="ExecutionStates.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Models;

using Workflow.Core.Models;

/// <summary>Which execution states are final.</summary>
public static class ExecutionStates
{
    /// <summary>Whether a run in this state is over.</summary>
    /// <param name="state">The state.</param>
    /// <returns><c>true</c> for completed, failed and cancelled.</returns>
    public static bool IsTerminal(this ExecutionState state)
        => state is ExecutionState.Completed or ExecutionState.Failed or ExecutionState.Cancelled;

    /// <summary>Throws unless <paramref name="state"/> is final.</summary>
    /// <param name="state">The state a run is to end in.</param>
    public static void RequireTerminal(ExecutionState state)
    {
        if (!state.IsTerminal())
        {
            throw new ArgumentOutOfRangeException(nameof(state), state, "A run can only end as completed, failed or cancelled.");
        }
    }
}
