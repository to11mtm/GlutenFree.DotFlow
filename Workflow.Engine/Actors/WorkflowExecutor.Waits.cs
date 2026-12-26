// <copyright file="WorkflowExecutor.Waits.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Actors;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Event;
using LanguageExt;
using Workflow.Core.Models;
using Workflow.Engine.Messages;
using Workflow.Engine.Services;
using Workflow.Persistence.Abstractions;

/// <summary>
/// Nodes that wait for an answer or a deadline (docs/architecture/plans/14-durable-wait.md, W3).
/// </summary>
/// <remarks>
/// Only the store says how a wait ended. A message about an answer, the deadline's timer and the regular look are all
/// just reasons to ask it, so none of them has to be reliable, and answer and deadline can't both win. While a node
/// waits it has no actor, and it is neither running nor settled, so the run can't complete without it.
/// </remarks>
public partial class WorkflowExecutor
{
    private const string CannotWait = "this server can't keep waits. That needs clustering, with SQLite or Postgres for the run history";

    private readonly IRunWaits? _runWaits;
    private readonly Dictionary<string, OpenWait> _waits = new(StringComparer.Ordinal);

    private void HandleNodeWaitRequested(NodeWaitRequested message)
    {
        if (DropIfTerminal(nameof(HandleNodeWaitRequested)))
        {
            return;
        }

        var nodeId = message.NodeId;
        if (_runWaits is null)
        {
            HandleNodeFailure(nodeId, new InvalidOperationException($"Node '{nodeId}' can't wait: {CannotWait}."));
            return;
        }

        // Its actor has nothing more to do. The inputs stay, for the node's record.
        if (_nodeActors.Remove(nodeId, out var actor))
        {
            Context.Unwatch(actor);
            Context.Stop(actor);
        }

        _runningNodes = _runningNodes.Remove(nodeId);
        _waits[nodeId] = new OpenWait(message.Wait.Deadline);
        TransitionNodeState(nodeId, NodeExecutionState.Waiting, DateTimeOffset.UtcNow);
        _log.Info("⏳ Node {NodeId} waits for an answer (deadline: {Deadline})", nodeId, message.Wait.Deadline?.ToString("O") ?? "none");

        // The answer can be there already.
        AskWait(nodeId);
    }

    // One question at a time: a second one while the first is on its way is asked after it.
    private void AskWait(string nodeId)
    {
        if (_ownershipLost || _context.IsTerminal || !_waits.TryGetValue(nodeId, out var wait) || wait.Over)
        {
            return;
        }

        if (wait.Asking)
        {
            wait.AskAgain = true;
            return;
        }

        wait.Timer?.Cancel();
        wait.Timer = null;
        wait.Asking = true;
        var waits = _runWaits!;
        var timeOut = wait.Deadline <= DateTimeOffset.UtcNow;
        var token = _executionCts.Token;
        Task.Run(
            async () =>
            {
                try
                {
                    return new WaitAsked(nodeId, await waits.SettleAsync(nodeId, timeOut, token).ConfigureAwait(false), null);
                }
                catch (Exception ex)
                {
                    return new WaitAsked(nodeId, null, ex);
                }
            }).PipeTo(Self);
    }

    private void HandleWaitAsked(WaitAsked message)
    {
        if (_ownershipLost || _context.IsTerminal || !_waits.TryGetValue(message.NodeId, out var wait))
        {
            return;
        }

        wait.Asking = false;
        switch (message)
        {
            case { Error: UnreadableAnswerException error }:
                HandleNodeFailure(message.NodeId, error);
                return;

            case { Error: { } error }:
                var delay = _lifecycleOptions.RecordBackoff(wait.Failures++);
                _log.Warning("⚠️ Could not ask how the wait of {0} stands: {1}. Trying again in {2}", message.NodeId, error.Message, delay);
                TickIn(message.NodeId, wait, delay);
                return;

            case { Outcome: null }:
                LoseOwnership();
                return;
        }

        var outcome = message.Outcome!;
        wait.Failures = 0;
        wait.Since = outcome.Since ?? wait.Since;
        if (outcome.State == WaitState.Open)
        {
            if (wait.AskAgain)
            {
                wait.AskAgain = false;
                AskWait(message.NodeId);
                return;
            }

            // At the latest at the deadline. Never one long timer: the scheduler has a limit, and clocks get corrected.
            var look = _lifecycleOptions.WaitPollInterval;
            if (wait.Deadline - DateTimeOffset.UtcNow is { } left && left < look)
            {
                look = left > TimeSpan.Zero ? left : TimeSpan.Zero;
            }

            TickIn(message.NodeId, wait, look);
            return;
        }

        EndWait(message.NodeId, wait, outcome);
    }

    // The wait is over, for good: the node completes like any other, through the port that says how.
    private void EndWait(string nodeId, OpenWait wait, WaitOutcome outcome)
    {
        Dictionary<string, object?> outputs;
        string[] ports;
        if (outcome.State == WaitState.TimedOut)
        {
            outputs = new() { [WaitRequest.TimedOutPort] = outcome.At };
            ports = new[] { WaitRequest.TimedOutPort };
        }
        else
        {
            object? answer;
            try
            {
                using var json = JsonDocument.Parse(outcome.Payload!);
                answer = NodeExecutor.ConvertJsonElement(json.RootElement);
            }
            catch (JsonException ex)
            {
                HandleNodeFailure(nodeId, new InvalidOperationException($"The answer to '{nodeId}' is not JSON.", ex));
                return;
            }

            outputs = new() { [WaitRequest.ReceivedPort] = answer, [WaitRequest.ReceivedAtPort] = outcome.At };
            ports = new[] { WaitRequest.ReceivedPort, WaitRequest.ReceivedAtPort };
        }

        _log.Info("⌛ The wait of node {NodeId} is over: {State}", nodeId, outcome.State);

        // It stays in the list until the node has completed (deciding its edges can take a moment), so that a
        // checkpoint in between still knows it. Asked again after a resume, the store says the same.
        wait.Over = true;
        var waited = DateTimeOffset.UtcNow - wait.Since;
        HandleNodeExecutionCompleted(new NodeExecutionCompleted(
            nodeId,
            outputs.ToHashMap(),
            _executionId,
            waited > TimeSpan.Zero ? waited : TimeSpan.Zero,
            null,
            null,
            new Arr<string>(ports)));
    }

    private void ResumeWaits()
    {
        foreach (var nodeId in _waits.Keys.ToList())
        {
            AskWait(nodeId);
        }
    }

    private void TickIn(string nodeId, OpenWait wait, TimeSpan delay)
        => wait.Timer = Context.System.Scheduler.ScheduleTellOnceCancelable(delay, Self, new WaitTick(nodeId), Self);

    private void ForgetWait(string nodeId)
    {
        if (_waits.Remove(nodeId, out var wait))
        {
            wait.Timer?.Cancel();
        }
    }

    private void CancelWaits(DateTimeOffset now)
    {
        foreach (var nodeId in _waits.Keys.ToList())
        {
            TransitionNodeState(nodeId, NodeExecutionState.Cancelled, now);
            _context = _context.WithNodeCancelled(nodeId);
            ForgetWait(nodeId);
        }
    }

    private void StopWaitTimers()
    {
        foreach (var wait in _waits.Values)
        {
            wait.Timer?.Cancel();
        }
    }

    private sealed class OpenWait(DateTimeOffset? deadline)
    {
        public DateTimeOffset? Deadline { get; } = deadline;

        public DateTimeOffset Since { get; set; } = DateTimeOffset.UtcNow;

        public ICancelable? Timer { get; set; }

        public bool Asking { get; set; }

        public bool AskAgain { get; set; }

        public bool Over { get; set; }

        public int Failures { get; set; }
    }

    private sealed record WaitTick(string NodeId);

    private sealed record WaitAsked(string NodeId, WaitOutcome? Outcome, Exception? Error);
}
