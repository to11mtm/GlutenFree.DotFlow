// <copyright file="CheckpointGate.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Actors;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Workflow.Engine.Models;
using Workflow.Engine.Services;

/// <summary>
/// The queue and sequence logic of checkpoint-gated starts (docs/architecture/plans/10-clustering.md):
/// a start is requested, a checkpoint captured after the request is saved, and only then does the
/// start go ahead. One save is in flight at a time; requests that arrive meanwhile wait for the next.
/// </summary>
/// <remarks>Owned by one <see cref="WorkflowExecutor"/>; not thread-safe.</remarks>
internal sealed class CheckpointGate
{
    private const char ConstructPrefix = '\u0001';

    // Requested, no checkpoint captured since~
    private readonly HashSet<string> _queued = new(StringComparer.Ordinal);

    // Covered by the checkpoint being saved right now~
    private HashSet<string> _inFlight = new(StringComparer.Ordinal);

    // Saved: allowed to start, but not started yet (paused, or the actor hasn't got to them)~
    private readonly List<string> _cleared = new();

    // Held back by a pause: cleared in the sense that nothing blocks them but the pause~
    private readonly HashSet<string> _deferred = new(StringComparer.Ordinal);

    private bool _saving;
    private bool _extraSave;

    /// <summary>Gets or sets the sequence of the last checkpoint taken (continues across resumes).</summary>
    public long Sequence { get; set; }

    /// <summary>Gets a value indicating whether a save is in flight.</summary>
    public bool IsSaving => _saving;

    /// <summary>Gets a value indicating whether a save should be started now.</summary>
    public bool NeedsSave => !_saving && (_queued.Count > 0 || _extraSave);

    /// <summary>Gets a value indicating whether any start is waiting for, or cleared by, a checkpoint.</summary>
    public bool HasPending => _queued.Count > 0 || _inFlight.Count > 0 || _cleared.Count > 0;

    /// <summary>Gets every key waiting for a checkpoint or cleared but not started.</summary>
    public IEnumerable<string> Pending => _queued.Concat(_inFlight).Concat(_cleared);

    /// <summary>Gets the keys a pause is holding back.</summary>
    public IEnumerable<string> Deferred => _deferred;

    /// <summary>Gets the cleared keys, in the order they were requested.</summary>
    public IReadOnlyList<string> Cleared => _cleared.ToList();

    /// <summary>Gets the key that gates a construct's spawn (as opposed to a node's start).</summary>
    /// <param name="nodeId">The construct node.</param>
    /// <returns>The key.</returns>
    public static string ConstructKey(string nodeId) => ConstructPrefix + nodeId;

    /// <summary>Gets a value indicating whether a key gates a construct's spawn.</summary>
    /// <param name="key">The key.</param>
    /// <returns>True for a construct key.</returns>
    public static bool IsConstructKey(string key) => key.Length > 0 && key[0] == ConstructPrefix;

    /// <summary>Gets the node a construct key belongs to.</summary>
    /// <param name="key">The construct key.</param>
    /// <returns>The node id.</returns>
    public static string NodeOf(string key) => key[1..];

    /// <summary>Gets a value indicating whether a key is waiting for a checkpoint or cleared but not started.</summary>
    /// <param name="key">The key.</param>
    /// <returns>True when it is pending.</returns>
    public bool IsPending(string key) => _queued.Contains(key) || _inFlight.Contains(key) || _cleared.Contains(key);

    /// <summary>Asks for a checkpoint that covers <paramref name="key"/>; a no-op when it is already pending.</summary>
    /// <param name="key">The node (or construct) key.</param>
    public void Queue(string key)
    {
        if (IsPending(key))
        {
            return;
        }

        _deferred.Remove(key);
        _queued.Add(key);
    }

    /// <summary>Asks for a checkpoint that doesn't gate anything (a retry's attempt count).</summary>
    public void RequestSave() => _extraSave = true;

    /// <summary>Remembers that a pause is holding a node back (it is still cleared to start, for resume).</summary>
    /// <param name="key">The node.</param>
    public void Defer(string key)
    {
        if (!IsPending(key))
        {
            _deferred.Add(key);
        }
    }

    /// <summary>Starts a save: everything queued so far is covered by the checkpoint taken next.</summary>
    /// <param name="sequence">The new checkpoint's sequence.</param>
    /// <returns>False when a save is in flight or nothing asks for one.</returns>
    public bool TryBeginSave(out long sequence)
    {
        if (!NeedsSave)
        {
            sequence = 0;
            return false;
        }

        sequence = ++Sequence;
        _inFlight = new HashSet<string>(_queued, StringComparer.Ordinal);
        _queued.Clear();
        _extraSave = false;
        _saving = true;
        return true;
    }

    /// <summary>The save that was in flight is durable: what it covered may start.</summary>
    /// <returns>The keys now cleared.</returns>
    public IReadOnlyList<string> Acknowledge()
    {
        _saving = false;
        var covered = _inFlight.ToList();
        _inFlight = new HashSet<string>(StringComparer.Ordinal);
        _cleared.AddRange(covered);
        return covered;
    }

    /// <summary>Takes a cleared key for starting it.</summary>
    /// <param name="key">The key.</param>
    /// <returns>True when it was cleared (and no longer is).</returns>
    public bool TryConsume(string key)
    {
        if (!_cleared.Remove(key))
        {
            return false;
        }

        _deferred.Remove(key);
        return true;
    }

    /// <summary>Forgets everything (the run is over or ownership is lost).</summary>
    public void Clear()
    {
        _queued.Clear();
        _inFlight.Clear();
        _cleared.Clear();
        _deferred.Clear();
        _saving = false;
        _extraSave = false;
    }

    /// <summary>
    /// Saves a checkpoint: retries a sink that throws a few times with a short backoff, and reports
    /// the result as a message for the executor (the task never touches actor state).
    /// </summary>
    /// <param name="sink">Where checkpoints go.</param>
    /// <param name="checkpoint">The checkpoint.</param>
    /// <param name="cancellationToken">The execution's token.</param>
    /// <param name="attempts">How many times to try.</param>
    /// <param name="firstDelay">The wait before the second try (doubles each time).</param>
    /// <returns>The outcome.</returns>
    public static async Task<CheckpointSaved> SaveAsync(
        IExecutionCheckpointSink sink,
        ExecutionCheckpoint checkpoint,
        CancellationToken cancellationToken,
        int attempts = 3,
        TimeSpan? firstDelay = null)
    {
        var delay = firstDelay ?? TimeSpan.FromMilliseconds(50);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var owned = await sink.SaveAsync(checkpoint, cancellationToken).ConfigureAwait(false);
                return new CheckpointSaved(
                    checkpoint.Sequence,
                    owned ? CheckpointSaveOutcome.Saved : CheckpointSaveOutcome.OwnershipLost,
                    null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new CheckpointSaved(checkpoint.Sequence, CheckpointSaveOutcome.Cancelled, null);
            }
            catch (Exception ex)
            {
                if (attempt >= attempts)
                {
                    return new CheckpointSaved(
                        checkpoint.Sequence,
                        CheckpointSaveOutcome.Failed,
                        $"{ex.GetType().Name}: {ex.Message} (after {attempt} attempts)");
                }

                try
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return new CheckpointSaved(checkpoint.Sequence, CheckpointSaveOutcome.Cancelled, null);
                }

                delay += delay;
            }
        }
    }
}

/// <summary>How a checkpoint save ended.</summary>
internal enum CheckpointSaveOutcome
{
    /// <summary>Durable.</summary>
    Saved,

    /// <summary>The sink said another node owns the execution now.</summary>
    OwnershipLost,

    /// <summary>The sink kept throwing.</summary>
    Failed,

    /// <summary>The execution's token was cancelled during the save.</summary>
    Cancelled,
}

/// <summary>A save finished (sent to the executor by the task that did it).</summary>
/// <param name="Sequence">The checkpoint's sequence.</param>
/// <param name="Outcome">How it ended.</param>
/// <param name="Error">Why it failed, for <see cref="CheckpointSaveOutcome.Failed"/>.</param>
internal sealed record CheckpointSaved(long Sequence, CheckpointSaveOutcome Outcome, string? Error);
