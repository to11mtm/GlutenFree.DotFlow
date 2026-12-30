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
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Engine.Models;
using Workflow.Engine.Serialization;
using Workflow.Engine.Services;
using Workflow.Modules.Builtin.Flow;
using Workflow.Persistence.Abstractions;

/// <summary>
/// Nodes that wait for an answer or a deadline (docs/architecture/plans/14-durable-wait.md, W3).
/// </summary>
/// <remarks>
/// Only the store says how a wait ended. A message about an answer, the deadline's timer and the regular look are all
/// just reasons to ask it, so none of them has to be reliable, and answer and deadline can't both win. While a node
/// waits it has no actor, and it is neither running nor settled, so the run can't complete without it.
/// <para>
/// When nothing but waits is left, the run is parked (W4): stored and given up in one transaction. While that is
/// under way the executor holds back whatever would change the run, because it doesn't know whether the run is still its own.
/// </para>
/// </remarks>
public partial class WorkflowExecutor
{
    private const string CannotWait = "this server can't keep waits. That needs SQLite or Postgres for the run history";

    private readonly IRunWaits? _runWaits;
    private readonly Dictionary<string, OpenWait> _waits = new(StringComparer.Ordinal);

    // Came while the run was being parked.
    private readonly List<(object Message, IActorRef Sender)> _held = new();
    private bool _parking;
    private bool _parked;
    private long _parkSequence;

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

        // Until the store has answered once: then it knows since when this waits, for how long and for what, and others can see it.
        var start = wait.Stored ? null : new WaitStart(wait.Since, wait.Deadline, _definition.Nodes.Where(n => n.Id == nodeId).Select(WaitModule.TypeOf).FirstOrDefault());
        var token = _executionCts.Token;
        Task.Run(
            async () =>
            {
                try
                {
                    return new WaitAsked(nodeId, await waits.SettleAsync(nodeId, timeOut, start, token).ConfigureAwait(false), null);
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
        wait.Stored = true;
        wait.KnownOpen = outcome.State == WaitState.Open;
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
        if (outcome.State == WaitState.Replaced)
        {
            outputs = new() { [WaitRequest.ReplacedPort] = new Dictionary<string, object?> { ["executionId"] = outcome.ReplacedBy?.ToString() }, [WaitRequest.AnsweredAtPort] = outcome.At };
            ports = new[] { WaitRequest.ReplacedPort, WaitRequest.AnsweredAtPort };
        }
        else if (outcome.State == WaitState.TimedOut)
        {
            outputs = new() { [WaitRequest.TimedOutPort] = outcome.At };
            ports = new[] { WaitRequest.TimedOutPort };
        }
        else
        {
            object? answer;
            object? by = null;
            bool? approved = null;
            var isApproval = _definition.Nodes.Exists(n => n.Id == nodeId && n.ModuleId == ApprovalModule.Id);
            try
            {
                using var json = JsonDocument.Parse(outcome.Payload!);
                answer = NodeExecutor.ConvertJsonElement(json.RootElement);
                approved = ApprovalAnswer.Read(json.RootElement);
                if (outcome.AnsweredBy is not null)
                {
                    using var answeredBy = JsonDocument.Parse(outcome.AnsweredBy);
                    by = NodeExecutor.ConvertJsonElement(answeredBy.RootElement);
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
            {
                // The endpoint refuses these: not JSON, text that isn't Unicode, or an object with the same name twice.
                HandleNodeFailure(nodeId, new InvalidOperationException($"The answer to '{nodeId}' is not JSON that a run can use.", ex));
                return;
            }

            if (isApproval && approved is null)
            {
                HandleNodeFailure(nodeId, new InvalidOperationException($"The answer to the approval '{nodeId}' is neither a yes nor a no. It needs {ApprovalAnswer.Rule}."));
                return;
            }

            // An approval calls them by other names, so that a workflow can't take any answer for a yes.
            var (port, atPort) = isApproval
                ? (approved!.Value ? WaitRequest.ApprovedPort : WaitRequest.RejectedPort, WaitRequest.AnsweredAtPort)
                : (WaitRequest.ReceivedPort, WaitRequest.ReceivedAtPort);
            outputs = new() { [port] = answer, [atPort] = outcome.At, [WaitRequest.AnsweredByPort] = by };
            ports = new[] { port, atPort, WaitRequest.AnsweredByPort };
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

    // ── Parking ──────────────────────────────────────────────────────────────────────────────

    /// <summary>The waits are all that is left of a run stored like this.</summary>
    private static bool OnlyWaited(ExecutionCheckpoint checkpoint) => checkpoint.Waits.Count > 0 && checkpoint.StartedNodes.Count == 0;

    // Asked after every message; the first conditions are the cheap ones.
    private void ParkIfOnlyWaiting()
    {
        if (_waits.Count == 0 || _runWaits is null || _parking || _parked || _ownershipLost || _isPaused
            || _context.State != ExecutionState.Running
            || _runningNodes.Count > 0
            || _pendingRetryCancellations.Count > 0
            || _constructs.RunningCount > 0
            || _errorHandlers.RunningCount > 0
            || _pendingPersistence > 0 // node records and variables are written by this executor
            || _beginInFlight
            || _gate is { HasPending: true } or { IsSaving: true } or { NeedsSave: true })
        {
            return;
        }

        var soon = DateTimeOffset.UtcNow + _lifecycleOptions.ParkAhead;
        if (_waits.Values.Any(w => w.Over || w.Asking || !w.KnownOpen || w.Deadline <= soon))
        {
            return;
        }

        var checkpoint = BuildCheckpoint(_gate is null ? _parkSequence + 1 : _gate.Sequence + 1);
        if (checkpoint.NotResumableReason is not null)
        {
            return;
        }

        _parkSequence = checkpoint.Sequence;
        if (_gate is not null)
        {
            _gate.Sequence = checkpoint.Sequence;
        }

        _parking = true;
        var waits = _runWaits;
        var options = _lifecycleOptions;
        var log = _log;
        var id = _executionId;
        var stopping = _recordRetries.Token;
        Task.Run(
            async () =>
            {
                // Until there is an answer: a call that failed may still have parked the run.
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        return new ParkAnswered(await waits.ParkAsync(checkpoint, stopping).ConfigureAwait(false), null);
                    }
                    catch (WireSerializationException ex)
                    {
                        return new ParkAnswered(ParkResult.WaitOver, ex);
                    }
                    catch (Exception ex)
                    {
                        var delay = options.RecordBackoff(attempt);
                        log.Warning("⚠️ Could not put execution {0} aside while it waits: {1}. Trying again in {2}", id, ex.Message, delay);
                        if (!await DelayAsync(delay, stopping).ConfigureAwait(false))
                        {
                            return new ParkAnswered(ParkResult.NotOwned, null); // stopping; nobody reads this
                        }
                    }
                }
            }).PipeTo(Self);
    }

    // True when the message must not be handled now.
    private bool HoldWhileParking(object message)
    {
        if (_parked)
        {
            // The run isn't ours any more. The parent knows what to do with these.
            if (message is CancelExecution or WaitAnswered)
            {
                Context.Parent.Forward(message);
            }

            return message is not (StopParked or GetWorkflowStatus or GetProgress);
        }

        if (_parking && message is CancelExecution or PauseExecution or WaitAnswered or WaitTick)
        {
            _held.Add((message, Sender));
            return true;
        }

        return false;
    }

    private void HandleParkAnswered(ParkAnswered message)
    {
        _parking = false;
        var held = _held.ToList();
        _held.Clear();
        if (_context.IsTerminal || _ownershipLost)
        {
            return;
        }

        if (message.Error is not null)
        {
            FailWorkflow(new InvalidOperationException(
                $"The execution can't wait here, because it can't be stored: {message.Error.Message}", message.Error));
            return;
        }

        switch (message.Result)
        {
            case ParkResult.NotOwned:
                LoseOwnership();
                return;

            case ParkResult.Parked:
                _log.Info("💤 Execution {ExecutionId} is put aside until one of its waits is over", _executionId);
                TransitionExecutionState(ExecutionState.Waiting, DateTimeOffset.UtcNow, "Only waits are left");
                _parked = true;
                StopWaitTimers();
                Context.Parent.Tell(new ExecutionParked(_executionId));
                foreach (var (waiting, sender) in held.Where(h => h.Message is CancelExecution or WaitAnswered))
                {
                    Context.Parent.Tell(waiting, sender);
                }

                return;

            default:
                foreach (var (waiting, sender) in held)
                {
                    Self.Tell(waiting, sender);
                }

                // One of them has ended meanwhile. Asking says which.
                ResumeWaits();
                return;
        }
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

        /// <summary>Whether the store knows that it has begun.</summary>
        public bool Stored { get; set; }

        public bool Asking { get; set; }

        public bool AskAgain { get; set; }

        public bool Over { get; set; }

        /// <summary>Whether the store said since that it is open.</summary>
        public bool KnownOpen { get; set; }

        public int Failures { get; set; }
    }

    private sealed record WaitTick(string NodeId);

    private sealed record ParkAnswered(ParkResult Result, Exception? Error);

    private sealed record WaitAsked(string NodeId, WaitOutcome? Outcome, Exception? Error);
}
