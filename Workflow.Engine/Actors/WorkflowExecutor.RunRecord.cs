// <copyright file="WorkflowExecutor.RunRecord.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Actors;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Event;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Persistence.Models;

/// <summary>
/// The run's record (docs/architecture/plans/13-run-groundwork.md, G3). No node starts before the record says that
/// this executor has the run, and the executor doesn't go away before the record says how the run ended.
/// </summary>
/// <remarks>
/// Both writes are conditional. A failed database call is not the same as "the condition didn't hold": the first is
/// tried again, the second is an answer.
/// <para>
/// Whether a run starts, and how it ended, never depends on its inputs or outputs. A store can refuse a value (Postgres
/// a null character, NATS more than its message limit), and that looks like any other failed call. So from the third
/// attempt on, one that fails is repeated at once without the values. If the database is away, that fails as well, and
/// the values are still there for the next attempt.
/// </para>
/// </remarks>
public partial class WorkflowExecutor
{
    /// <summary>How long the end of a run waits for node records at most.</summary>
    private static readonly TimeSpan NodeRecordPatience = TimeSpan.FromSeconds(2);

    /// <summary>Names this executor to the history, so that repeating a begin isn't taken for a second executor.</summary>
    private readonly Guid _beginToken = Guid.NewGuid();

    /// <summary>Ends the retries of begin and end when the actor stops.</summary>
    private readonly CancellationTokenSource _recordRetries = new();

    /// <summary>The node records that are being written.</summary>
    private readonly List<Task> _nodeRecordWrites = new();

    private bool _beginInFlight;
    private RunEnd? _endToWrite;
    private bool _endUnwritten;
    private bool _stopOverdue;

    private enum BeginOutcome
    {
        /// <summary>The run is ours.</summary>
        Begun,

        /// <summary>Another executor has it, or it already ended.</summary>
        Taken,

        /// <summary>The database kept failing, or the run ended meanwhile.</summary>
        GaveUp,
    }

    private void QueueBeginRun(DateTimeOffset startedAt)
    {
        _pendingPersistence++;
        _beginInFlight = true;
        if (_executionHistoryRepository is not { } history)
        {
            Self.Tell(new RunBegun(BeginOutcome.Begun, null));
            return;
        }

        var record = new ExecutionRecord(
            ExecutionId: _executionId,
            WorkflowId: _definition.Id,
            State: ExecutionState.Running,
            StartedAt: startedAt,
            Inputs: Secrets.Map(new Dictionary<string, object?>(_workflowInputs)),
            TriggeredBy: _triggeredBy,
            WorkflowRevision: _definition.Revision,
            BeginToken: _beginToken);
        var options = _lifecycleOptions;
        var log = _log;

        // A run that is cancelled while its begin keeps failing needs no more attempts.
        var over = CancellationTokenSource.CreateLinkedTokenSource(_executionCts.Token, _recordRetries.Token);

        Task.Run(
            async () =>
            {
                using (over)
                {
                    var clock = Stopwatch.StartNew();
                    for (var attempt = 0; ; attempt++)
                    {
                        try
                        {
                            var (ours, bare) = await WriteAsync(
                                attempt,
                                () => history.BeginExecutionAsync(record),
                                () => history.BeginExecutionAsync(record with { Inputs = null })).ConfigureAwait(false);
                            if (ours && bare)
                            {
                                log.Warning("⚠️ The inputs of {0} could not be saved with its record", record.ExecutionId);
                            }

                            return new RunBegun(ours ? BeginOutcome.Begun : BeginOutcome.Taken, null);
                        }
                        catch (Exception ex)
                        {
                            var delay = options.RecordBackoff(attempt);
                            if (over.IsCancellationRequested || clock.Elapsed + delay > options.BeginTimeLimit)
                            {
                                return new RunBegun(BeginOutcome.GaveUp, ex.Message);
                            }

                            log.Warning("⚠️ Could not record the start of {0}: {1}. It waits; trying again in {2}", record.ExecutionId, ex.Message, delay);
                            if (!await DelayAsync(delay, over.Token).ConfigureAwait(false))
                            {
                                return new RunBegun(BeginOutcome.GaveUp, ex.Message);
                            }
                        }
                    }
                }
            }).PipeTo(Self);
    }

    private void HandleRunBegun(RunBegun message)
    {
        _beginInFlight = false;
        _executionRecordReady = message.Outcome == BeginOutcome.Begun;

        if (_endToWrite is { } end)
        {
            // It ended (was cancelled) while the begin was under way.
            if (message.Outcome == BeginOutcome.Taken)
            {
                _log.Warning("🚫 Execution {0} ended here, but another executor has it or it already had an end; writing nothing", _executionId);
                _endUnwritten = false;
            }
            else
            {
                WriteEnd(end);
            }
        }
        else if (message.Outcome == BeginOutcome.Begun)
        {
            StartInitialNodes();
        }
        else if (message.Outcome == BeginOutcome.Taken)
        {
            StandDown("another executor has it, or it already ended");

            // No terminal event will come from here, so whoever counts running runs has to hear it this way.
            Context.System.EventStream.Publish(new ExecutionLeftNode(_executionId));
            return;
        }
        else
        {
            FailWorkflow(new InvalidOperationException(
                $"The run was not started, because its start could not be recorded: {message.Error}"));
        }

        OnPersistenceAck();
    }

    private void QueueEndRun(
        ExecutionState state,
        DateTimeOffset endTime,
        string? error = null,
        IReadOnlyList<KeyValuePair<string, Dictionary<string, object?>>>? endNodes = null)
    {
        if (_executionHistoryRepository is null)
        {
            return;
        }

        _endToWrite = new RunEnd(state, endTime, Secrets.Text(error), endNodes, Secrets);
        _endUnwritten = true;

        // Not both at once: the begin could land after the end was refused for lack of a record.
        if (!_beginInFlight)
        {
            WriteEnd(_endToWrite);
        }
    }

    private void WriteEnd(RunEnd end)
    {
        var history = _executionHistoryRepository!;
        var executionId = _executionId;
        var options = _lifecycleOptions;
        var log = _log;
        var stopping = _recordRetries.Token;
        var nodeRecords = Task.WhenAll(_nodeRecordWrites); // these never fail

        // Less than the time this executor stays for its writes, or the end would be too late in a cluster.
        var patience = _lifecycleOptions.PersistenceAckTimeout / 2;
        if (patience > NodeRecordPatience)
        {
            patience = NodeRecordPatience;
        }

        _pendingPersistence++;
        Task.Run(
            async () =>
            {
                // Whoever sees that the run ended should find all its node records. But one that hangs doesn't keep the
                // end from being written.
                await Task.WhenAny(nodeRecords, Task.Delay(patience, CancellationToken.None)).ConfigureAwait(false);

                var outputs = StoredOutputs(end, executionId, log);
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (!await StillOwnedAsync().ConfigureAwait(false))
                        {
                            return new RunEndWritten(end.State, NoLongerOwned);
                        }

                        var (result, bare) = await WriteAsync(
                            attempt,
                            () => history.EndExecutionAsync(executionId, end.State, end.At, end.Error, outputs: outputs),
                            outputs is null ? null : () => history.EndExecutionAsync(executionId, end.State, end.At, end.Error)).ConfigureAwait(false);
                        if (bare && result == EndExecutionResult.Ended)
                        {
                            log.Warning("⚠️ The outputs of {0} could not be saved with its record", executionId);
                        }

                        return new RunEndWritten(end.State, result switch
                        {
                            EndExecutionResult.Unchanged => "it already had an end, which stays",
                            EndExecutionResult.Missing => "there is no record of it",
                            _ => null,
                        });
                    }
                    catch (Exception ex)
                    {
                        var delay = options.RecordBackoff(attempt);
                        log.Warning("⚠️ Could not record that {0} ended as {1}: {2}. Trying again in {3}", executionId, end.State, ex.Message, delay);
                        if (!await DelayAsync(delay, stopping).ConfigureAwait(false))
                        {
                            return new RunEndWritten(end.State, $"the executor stopped first ({ex.Message})");
                        }
                    }
                }
            }).PipeTo(Self);
    }

    private void HandleRunEndWritten(RunEndWritten message)
    {
        _endUnwritten = false;
        if (message.Problem is not null)
        {
            _log.Info("📊 Execution {0} ended as {1}, not recorded: {2}", _executionId, message.State, message.Problem);
        }

        OnPersistenceAck();
        if (_stopOverdue)
        {
            StopSelf("persistence acks timed out");
        }
    }

    // Some write hangs. The end of the run is the one that can't be given up on: without clustering nobody else
    // writes it, and the run would stay Running until the next start.
    private void HandleTerminalStopTimedOut()
    {
        if (_endUnwritten && _stillOwned is null)
        {
            _stopOverdue = true;
            return;
        }

        StopSelf("persistence acks timed out");
    }

    // Bare: the values were left out, because the store took the record only without them.
    private static async Task<(T Result, bool Bare)> WriteAsync<T>(int attempt, Func<Task<T>> write, Func<Task<T>>? withoutValues)
    {
        try
        {
            return (await write().ConfigureAwait(false), false);
        }
        catch (Exception) when (attempt >= 2 && withoutValues is not null)
        {
            return (await withoutValues().ConfigureAwait(false), true);
        }
    }

    private static Dictionary<string, object?>? StoredOutputs(RunEnd end, Guid executionId, ILoggingAdapter log)
    {
        if (end.EndNodes is null)
        {
            return null;
        }

        try
        {
            return RunOutputs.ToStored(end.EndNodes, end.Secrets);
        }
        catch (Exception ex)
        {
            log.Warning("⚠️ The outputs of {0} can't be saved, only that it completed: {1}", executionId, end.Secrets.Text(ex.Message));
            return null;
        }
    }

    // False when it was cancelled.
    private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private sealed record RunEnd(
        ExecutionState State,
        DateTimeOffset At,
        string? Error,
        IReadOnlyList<KeyValuePair<string, Dictionary<string, object?>>>? EndNodes,
        SecretRedactor Secrets);

    private sealed record RunBegun(BeginOutcome Outcome, string? Error);

    /// <summary>The end was written (<c>Problem</c> is null), or never will be.</summary>
    private sealed record RunEndWritten(ExecutionState State, string? Problem);
}
