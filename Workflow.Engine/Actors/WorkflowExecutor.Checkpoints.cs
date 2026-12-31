// <copyright file="WorkflowExecutor.Checkpoints.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Actors;

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Akka.Event;
using LanguageExt;
using Workflow.Core.Models;
using Workflow.Engine.Messages;
using Workflow.Engine.Models;
using Workflow.Engine.Services;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>
/// Checkpointing and resume (docs/architecture/plans/10-clustering.md). With an
/// <see cref="IExecutionCheckpointSink"/> no node starts until a checkpoint that holds everything
/// leading to it, with the node listed as cleared to start, is durable. Without a sink none of this runs.
/// </summary>
public partial class WorkflowExecutor
{
    private readonly IExecutionCheckpointSink? _checkpointSink;
    private readonly ExecutionCheckpoint? _resumeFrom;
    private readonly CheckpointGate? _gate;
    private readonly ExecutionStartOptions? _startOptions;

    // A construct node that completed but whose construct waits for a checkpoint carrying "in flight"~
    private readonly Dictionary<string, (NodeExecutionCompleted Message, IReadOnlyList<ConnectionDefinition>? Fired)> _pendingConstructStarts = new();

    private bool _ownershipLost;
    private bool _flushQueued;
    private (int Completed, int Skipped, int Failed, int Constructs, int Handlers, int Waits) _settled;

    /// <summary>
    /// Asks for a checkpoint whenever a message settled something, even if nothing can start yet (a
    /// branch waiting at a join): otherwise a crash would repeat it. Covers every handler in one place.
    /// </summary>
    /// <inheritdoc/>
    protected override bool AroundReceive(Receive receive, object message)
    {
        if (HoldWhileParking(message))
        {
            return true;
        }

        var handled = base.AroundReceive(receive, message);
        if (_gate is not null)
        {
            var settled = (_completedNodes.Count, _skippedNodes.Count, _failedNodes.Count, _constructs.RunningCount, _errorHandlers.RunningCount, _waits.Count);
            if (settled != _settled)
            {
                _settled = settled;
                RequestCheckpointSave();
            }
        }

        ParkIfOnlyWaiting();
        return handled;
    }

    /// <summary>Whether a node waits for a checkpoint (or has one and waits for the pause to end).</summary>
    private bool IsPendingStart(string nodeId) => _gate?.IsPending(nodeId) == true;

    /// <summary>
    /// Holds a node back until a checkpoint covering it is saved.
    /// </summary>
    /// <returns>True when the node must wait; false when it may start now.</returns>
    private bool GateNodeStart(string nodeId)
    {
        if (_gate is null || _gate.TryConsume(nodeId))
        {
            return false;
        }

        _gate.Queue(nodeId);
        RequestFlush();
        return true;
    }

    /// <summary>
    /// A construct's body is about to start: save a checkpoint (which then says "not resumable") first.
    /// </summary>
    /// <returns>True when the rest of the node's completion waits for that checkpoint.</returns>
    private bool DeferConstructStart(NodeExecutionCompleted message, IReadOnlyList<ConnectionDefinition>? fired)
    {
        if (_gate is null || !_constructs.HasRequest(message.NodeId))
        {
            return false;
        }

        _pendingConstructStarts[message.NodeId] = (message, fired);
        _gate.Queue(CheckpointGate.ConstructKey(message.NodeId));
        RequestFlush();
        return true;
    }

    private void ContinueConstructStart(string nodeId)
    {
        _gate!.TryConsume(CheckpointGate.ConstructKey(nodeId));
        if (_pendingConstructStarts.Remove(nodeId, out var pending))
        {
            AfterNodeCompleted(pending.Message, pending.Fired);
        }
    }

    /// <summary>A retry's attempt count should be durable before the delay is over.</summary>
    private void RequestCheckpointSave()
    {
        if (_gate is null)
        {
            return;
        }

        _gate.RequestSave();
        RequestFlush();
    }

    /// <summary>After a pause: start what was cleared while paused.</summary>
    private void ReleaseClearedNodes()
    {
        if (_gate is null)
        {
            return;
        }

        foreach (var key in _gate.Cleared)
        {
            if (_ownershipLost || _context.IsTerminal || _isPaused)
            {
                return;
            }

            if (!CheckpointGate.IsConstructKey(key))
            {
                ExecuteNode(key);
            }
        }
    }

    // One message per burst of requests, so a fan-out is covered by one save~
    private void RequestFlush()
    {
        if (_flushQueued)
        {
            return;
        }

        _flushQueued = true;
        Self.Tell(CheckpointFlush.Instance);
    }

    private void HandleCheckpointFlush(CheckpointFlush message)
    {
        _flushQueued = false;
        if (_gate is null || _checkpointSink is null || _ownershipLost || _context.IsTerminal)
        {
            return;
        }

        if (!_gate.TryBeginSave(out var sequence))
        {
            return; // a save is in flight; its acknowledgement asks again if more is queued
        }

        // Captured here, on the actor thread; the task only sees the immutable copy~
        var checkpoint = BuildCheckpoint(sequence);
        var sink = _checkpointSink;
        var token = _executionCts.Token;
        Task.Run(() => CheckpointGate.SaveAsync(sink, checkpoint, token)).PipeTo(Self);
    }

    private void HandleCheckpointSaved(CheckpointSaved message)
    {
        if (_gate is null || _ownershipLost || _context.IsTerminal)
        {
            _log.Debug(
                "⏭️ Ignoring checkpoint {Sequence} ({Outcome}) for execution {ExecutionId}: it is over",
                message.Sequence,
                message.Outcome,
                _executionId);
            return;
        }

        switch (message.Outcome)
        {
            case CheckpointSaveOutcome.Saved:
                _log.Debug("💾 Checkpoint {Sequence} saved for execution {ExecutionId}", message.Sequence, _executionId);
                foreach (var key in _gate.Acknowledge())
                {
                    if (_ownershipLost || _context.IsTerminal)
                    {
                        break;
                    }

                    if (CheckpointGate.IsConstructKey(key))
                    {
                        ContinueConstructStart(CheckpointGate.NodeOf(key));
                    }
                    else
                    {
                        ExecuteNode(key);
                    }
                }

                if (_gate.NeedsSave)
                {
                    RequestFlush();
                }

                break;

            case CheckpointSaveOutcome.OwnershipLost:
                LoseOwnership();
                break;

            case CheckpointSaveOutcome.Cancelled:
                FailWorkflow(new InvalidOperationException(
                    "A checkpoint save was cancelled, so the nodes waiting for it were not started."));
                break;

            default:
                FailWorkflow(new InvalidOperationException(
                    $"The execution checkpoint could not be saved, so the nodes waiting for it were not started: {message.Error}"));
                break;
        }
    }

    /// <summary>
    /// The sink says another node owns this execution: stop at once. No node starts, no terminal event
    /// is published and nothing is written to the history or state stores.
    /// </summary>
    private void LoseOwnership() => StandDown("it is owned by another node now");

    // Stops without writing anything: the run is someone else's.
    private void StandDown(string reason)
    {
        _ownershipLost = true;
        _log.Warning(
            "🚫 Execution {ExecutionId} is not run here: {Reason}; stopping without writing anything",
            _executionId,
            reason);

        _gate?.Clear();
        _pendingConstructStarts.Clear();
        _executionCts.Cancel();
        foreach (var child in Context.GetChildren())
        {
            Context.Unwatch(child);
            Context.Stop(child);
        }

        _nodeActors.Clear();
        _runningNodes = LanguageExt.HashSet<string>.Empty;
        StopSelf(reason);
    }

    #region Capture

    private ExecutionCheckpoint BuildCheckpoint(long sequence)
    {
        var retrying = _pendingRetryCancellations.Keys.ToHashSet(StringComparer.Ordinal);
        var nodeIds = _definition.Nodes.Select(n => n.Id).ToList();
        var started = StartedNodeIds(nodeIds, retrying);

        var inactive = new List<int>();
        for (var i = 0; i < _definition.Connections.Count; i++)
        {
            if (_inactiveEdges.Contains(_definition.Connections[i]))
            {
                inactive.Add(i);
            }
        }

        return new ExecutionCheckpoint
        {
            ExecutionId = _executionId,
            Sequence = sequence,
            Definition = _definition,
            Inputs = new Dictionary<string, object?>(_workflowInputs),
            StartOptions = _startOptions,
            StartedAt = _startedAt,
            Variables = CurrentVariables(),
            CompletedNodes = nodeIds.Where(n => _completedNodes.Contains(n)).ToList(),
            FailedNodes = nodeIds.Where(n => _failedNodes.Contains(n) && !retrying.Contains(n)).ToList(),
            SkippedNodes = nodeIds.Where(n => _skippedNodes.Contains(n)).ToList(),
            NodeOutputs = _nodeOutputs.ToDictionary(
                kv => kv.Key,
                kv => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>(kv.Value)),
            InactiveEdges = inactive,
            ActivatedNodes = _dispatchCore!.ActivatedNodes.ToList(),
            RetryAttempts = new Dictionary<string, int>(_nodeRetryAttempts),
            StartedNodes = started,
            Waits = _waits.ToDictionary(w => w.Key, w => w.Value.Deadline),
            NotResumableReason = NotResumableReason(started),
            ResumesWithoutProgress = ResumesWithoutProgressNow(),
        };
    }

    // 0 unless this run was resumed and has completed no more nodes than the checkpoint it resumed from; the
    // first checkpoint after a resume is saved before any node starts, so a crashing node is counted.
    private int ResumesWithoutProgressNow() =>
        _resumeFrom is { } from && _completedNodes.Count <= from.CompletedNodes.Count
            ? from.ResumesWithoutProgress + 1
            : 0;

    // Cleared to start and not settled: running, waiting for a save, held by a pause, or in a retry delay~
    private List<string> StartedNodeIds(List<string> nodeIds, System.Collections.Generic.HashSet<string> retrying)
    {
        var started = new System.Collections.Generic.HashSet<string>(retrying, StringComparer.Ordinal);
        foreach (var nodeId in _runningNodes)
        {
            started.Add(nodeId);
        }

        foreach (var key in (_gate is null ? Array.Empty<string>() : _gate.Pending.Concat(_gate.Deferred)).Where(k => !CheckpointGate.IsConstructKey(k)))
        {
            started.Add(key);
        }

        return nodeIds
            .Where(n => started.Contains(n) && !_completedNodes.Contains(n) && !_skippedNodes.Contains(n))
            .ToList();
    }

    /// <summary>
    /// Why a run saved now couldn't be resumed: something is in flight whose inner progress isn't
    /// checkpointed, so resuming would repeat all of it. Null once it has settled.
    /// </summary>
    private string? NotResumableReason(IReadOnlyList<string> started)
    {
        if (_constructs.RunningNodeIds.FirstOrDefault() is { } construct)
        {
            return $"'{construct}' (a loop, parallel, try/catch or transaction) is running";
        }

        if (_gate?.Pending.FirstOrDefault(CheckpointGate.IsConstructKey) is { } starting)
        {
            return $"'{CheckpointGate.NodeOf(starting)}' (a loop, parallel, try/catch or transaction) is about to start";
        }

        if (_errorHandlers.RunningCount > 0)
        {
            return "an error handler path is running";
        }

        if (_loopContextStack.Count > 0 || _boundaryStack.Count > 0)
        {
            return "a loop or try/catch scope is open";
        }

        foreach (var nodeId in started)
        {
            if (FindStreamRegion(nodeId) is not null)
            {
                return $"'{nodeId}' belongs to a streaming region";
            }

            var errorHandling = GetNodeDefinition(nodeId)?.ErrorHandling ?? _definition.ErrorHandling;
            if (errorHandling?.OnErrorBehavior == ErrorBehavior.UseErrorHandler)
            {
                return $"'{nodeId}' may start an error handler path if it fails";
            }
        }

        return null;
    }

    #endregion

    #region Resume

    private void StartResumed(ExecutionCheckpoint checkpoint)
    {
        if (ValidateResume(checkpoint) is { } problem)
        {
            _log.Error("❌ Execution {ExecutionId} can't be resumed: {Problem}", _executionId, problem);
            FailWorkflow(new InvalidOperationException(OnlyWaited(checkpoint)
                ? $"The execution could not go on after its wait: {problem}"
                : $"The execution could not be resumed after a node failure: {problem}"));
            return;
        }

        _log.Info(
            "🔁 Resuming execution {ExecutionId} from checkpoint {Sequence} ({Started} node(s) to start)",
            _executionId,
            checkpoint.Sequence,
            checkpoint.StartedNodes.Count);

        RestoreFrom(checkpoint);
        if (OnlyWaited(checkpoint))
        {
            // It says "going on", not "started": whoever counts or shows starts has seen this run start.
            _context = _context.WithState(ExecutionState.Waiting, DateTimeOffset.UtcNow, "Stored while it waited");
        }

        TransitionExecutionState(ExecutionState.Running, DateTimeOffset.UtcNow, "Execution resumed");
        _executionTimer.Start();

        // The redactor needs the stored secret names too, or a stored secret could reach the history~
        if (_serviceProvider.GetService(typeof(ISecretVariableCatalog)) is not ISecretVariableCatalog catalog)
        {
            ApplyResumedSecrets(Array.Empty<string>());
            ContinueResume();
            return;
        }

        var workflowId = _definition.Id;
        Task.Run(
            async () =>
            {
                try
                {
                    var names = new List<string>();
                    names.AddRange(await catalog.SecretNamesAsync(VariableScope.Global).ConfigureAwait(false));
                    names.AddRange(await catalog.SecretNamesAsync(VariableScope.ForWorkflow(workflowId)).ConfigureAwait(false));
                    return new ResumeSecretsLoaded(names, null);
                }
                catch (Exception ex)
                {
                    return new ResumeSecretsLoaded(Array.Empty<string>(), ex.Message);
                }
            }).PipeTo(Self);
    }

    private void HandleResumeSecretsLoaded(ResumeSecretsLoaded message)
    {
        if (DropIfTerminal(nameof(HandleResumeSecretsLoaded)))
        {
            return;
        }

        if (message.Error is not null)
        {
            FailWorkflow(new InvalidOperationException(
                $"The execution could not be resumed after a node failure: the secret variable names could not be loaded ({message.Error})"));
            return;
        }

        ApplyResumedSecrets(message.Names);
        ContinueResume();
    }

    private void ApplyResumedSecrets(IEnumerable<string> storedSecretNames)
        => ExecutionSecrets.Set(_executionId, SecretRedactor.For(_definition, ToPairs(_context.Variables), storedSecretNames));

    private void ContinueResume()
    {
        var checkpoint = _resumeFrom!;
        var toStart = checkpoint.StartedNodes
            .Where(n => !_completedNodes.Contains(n) && !_skippedNodes.Contains(n) && !_failedNodes.Contains(n))
            .ToList();

        ResumeWaits();
        if (toStart.Count == 0 && _waits.Count > 0)
        {
            return;
        }

        if (toStart.Count == 0)
        {
            if (IsWorkflowComplete())
            {
                CompleteWorkflow();
            }
            else
            {
                FailWorkflow(new InvalidOperationException(
                    "The execution could not be resumed after a node failure: the checkpoint has nothing left to run, yet not every node is settled."));
            }

            return;
        }

        // Through the gate like any other start: a first checkpoint is saved, then they run~
        foreach (var nodeId in toStart)
        {
            if (_context.IsTerminal)
            {
                return;
            }

            ExecuteNode(nodeId);
        }
    }

    /// <summary>Whether this executor can continue from the checkpoint; the problem, or null.</summary>
    private string? ValidateResume(ExecutionCheckpoint checkpoint)
    {
        if (checkpoint.Version != ExecutionCheckpoint.CurrentVersion)
        {
            return $"the checkpoint has format version {checkpoint.Version}, this node reads version {ExecutionCheckpoint.CurrentVersion}";
        }

        if (checkpoint.ExecutionId != _executionId)
        {
            return $"the checkpoint belongs to execution {checkpoint.ExecutionId}";
        }

        if (checkpoint.NotResumableReason is { } reason)
        {
            return $"the last checkpoint was taken while {reason}, and its inner progress isn't saved";
        }

        if (checkpoint.Waits.Count > 0 && _runWaits is null)
        {
            return $"node '{checkpoint.Waits.Keys.First()}' was waiting, and {CannotWait}";
        }

        if (checkpoint.Definition.Id != _definition.Id
            || checkpoint.Definition.Nodes.Count != _definition.Nodes.Count
            || checkpoint.Definition.Connections.Count != _definition.Connections.Count)
        {
            return "the checkpoint is for a different workflow definition";
        }

        var known = _definition.Nodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var allIds = checkpoint.CompletedNodes
            .Concat(checkpoint.FailedNodes)
            .Concat(checkpoint.SkippedNodes)
            .Concat(checkpoint.StartedNodes)
            .Concat(checkpoint.Waits.Keys)
            .Concat(checkpoint.ActivatedNodes)
            .Concat(checkpoint.NodeOutputs.Keys)
            .Concat(checkpoint.RetryAttempts.Keys);
        if (allIds.FirstOrDefault(id => !known.Contains(id)) is { } unknown)
        {
            return $"the checkpoint mentions node '{unknown}', which isn't in the workflow";
        }

        if (checkpoint.InactiveEdges.Any(i => i < 0 || i >= _definition.Connections.Count))
        {
            return "the checkpoint refers to a connection that isn't in the workflow";
        }

        // Everything before a node that is to run has to be settled; anything else is a corrupt checkpoint~
        var settled = checkpoint.CompletedNodes.Concat(checkpoint.SkippedNodes).ToHashSet(StringComparer.Ordinal);
        foreach (var nodeId in checkpoint.StartedNodes.Concat(checkpoint.Waits.Keys).Where(n => !settled.Contains(n)))
        {
            var unfinished = _nodePredecessors[nodeId].FirstOrDefault(p => !settled.Contains(p));
            if (unfinished is not null)
            {
                return $"node '{nodeId}' is to run, but '{unfinished}' before it hasn't finished";
            }
        }

        return null;
    }

    private void RestoreFrom(ExecutionCheckpoint checkpoint)
    {
        _startedAt = checkpoint.StartedAt;

        foreach (var nodeId in checkpoint.CompletedNodes)
        {
            _completedNodes = _completedNodes.Add(nodeId);
            _context = _context.WithNodeState(nodeId, NodeExecutionState.Completed);
        }

        foreach (var nodeId in checkpoint.FailedNodes)
        {
            _failedNodes = _failedNodes.Add(nodeId);
            _context = _context.WithNodeState(nodeId, NodeExecutionState.Failed);
        }

        foreach (var nodeId in checkpoint.SkippedNodes)
        {
            _skippedNodes = _skippedNodes.Add(nodeId);
            _context = _context.WithNodeState(nodeId, NodeExecutionState.Skipped);
        }

        foreach (var (nodeId, deadline) in checkpoint.Waits)
        {
            _waits[nodeId] = new OpenWait(deadline);
            _context = _context.WithNodeState(nodeId, NodeExecutionState.Waiting);
        }

        // Handler-only paths count as skipped, as they did when the run started~
        foreach (var nodeId in _errorOnlyNodes.Where(n => !_skippedNodes.Contains(n)))
        {
            _skippedNodes = _skippedNodes.Add(nodeId);
        }

        foreach (var (nodeId, outputs) in checkpoint.NodeOutputs)
        {
            _nodeOutputs[nodeId] = new Dictionary<string, object?>(outputs);
        }

        foreach (var index in checkpoint.InactiveEdges)
        {
            _inactiveEdges.Add(_definition.Connections[index]);
        }

        _dispatchCore!.RestoreActivated(checkpoint.ActivatedNodes);

        foreach (var (nodeId, attempts) in checkpoint.RetryAttempts)
        {
            _nodeRetryAttempts[nodeId] = attempts;
        }

        // The variables as they were saved: no re-hydrating from the variable store, no re-seeding~
        _context = _context with
        {
            Variables = checkpoint.Variables.Select(kv => (kv.Key, kv.Value)).ToHashMap(),
            StartTime = Option<DateTimeOffset>.Some(checkpoint.StartedAt),
        };

        _parkSequence = checkpoint.Sequence;
        if (_gate is not null)
        {
            _gate.Sequence = checkpoint.Sequence;
        }
    }

    #endregion

    private sealed class CheckpointFlush
    {
        public static readonly CheckpointFlush Instance = new();
    }

    private sealed record ResumeSecretsLoaded(IReadOnlyCollection<string> Names, string? Error);
}
