// <copyright file="IWorkflowHubClient.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.RealTime;

using System.Threading.Tasks;
using Workflow.Api.Contracts.RealTime;

/// <summary>
/// 📡 Phase 3.2 — The strongly-typed SignalR client contract for <see cref="WorkflowHub"/>. Each
/// method is a message a connected client can subscribe to (e.g. JS
/// <c>connection.on("ExecutionStarted", ...)</c>). Using a typed hub client makes broadcasts
/// compile-safe~ ✨.
/// </summary>
public interface IWorkflowHubClient
{
    /// <summary>Pushed when an execution starts running~ 🚀.</summary>
    /// <param name="e">The event payload.</param>
    /// <returns>A task.</returns>
    Task ExecutionStarted(ExecutionStartedEvent e);

    /// <summary>Pushed when an execution completes successfully~ 🎊.</summary>
    /// <param name="e">The event payload.</param>
    /// <returns>A task.</returns>
    Task ExecutionCompleted(ExecutionCompletedEvent e);

    /// <summary>Pushed when an execution fails~ 😿.</summary>
    /// <param name="e">The event payload.</param>
    /// <returns>A task.</returns>
    Task ExecutionFailed(ExecutionFailedEvent e);

    /// <summary>Pushed when a user cancels an execution (instead of <c>ExecutionFailed</c>)~ 🛑.</summary>
    /// <param name="e">The event payload.</param>
    /// <returns>A task.</returns>
    Task ExecutionCancelled(ExecutionCancelledEvent e);

    /// <summary>Pushed when a node starts executing~ ⚡.</summary>
    /// <param name="e">The event payload.</param>
    /// <returns>A task.</returns>
    Task NodeStarted(NodeStartedEvent e);

    /// <summary>Pushed when a node completes~ ✅.</summary>
    /// <param name="e">The event payload.</param>
    /// <returns>A task.</returns>
    Task NodeCompleted(NodeCompletedEvent e);

    /// <summary>Pushed when a node fails~ ⚠️.</summary>
    /// <param name="e">The event payload.</param>
    /// <returns>A task.</returns>
    Task NodeFailed(NodeFailedEvent e);

    /// <summary>Pushed when a node begins to wait for an answer or a deadline.</summary>
    /// <param name="e">The event payload.</param>
    /// <returns>A task.</returns>
    Task NodeWaiting(NodeWaitingEvent e);

    /// <summary>Pushed when an execution has only waits left.</summary>
    /// <param name="e">The event payload.</param>
    /// <returns>A task.</returns>
    Task ExecutionWaiting(ExecutionWaitingEvent e);

    /// <summary>Pushed when an execution goes on after a wait.</summary>
    /// <param name="e">The event payload.</param>
    /// <returns>A task.</returns>
    Task ExecutionContinued(ExecutionContinuedEvent e);

    /// <summary>Pushed on execution progress updates~ 💫.</summary>
    /// <param name="e">The event payload.</param>
    /// <returns>A task.</returns>
    Task ExecutionProgress(ExecutionProgressEvent e);

    /// <summary>
    /// 📡 Stage 7.6 — pushed while a streaming region runs (every <c>Streaming:ProgressIntervalMs</c>,
    /// only when the counts changed) and once more when it finishes (<c>Completed</c> = true).
    /// </summary>
    /// <param name="e">The event payload.</param>
    /// <returns>A task.</returns>
    Task StreamProgress(StreamProgressEvent e);

    /// <summary>Pushed to the caller right after subscribing to an execution (initial snapshot)~ 📸.</summary>
    /// <param name="e">The snapshot payload.</param>
    /// <returns>A task.</returns>
    Task ExecutionSnapshot(ExecutionSnapshotEvent e);
}
