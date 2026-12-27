// <copyright file="ExecutionEntity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

using Akka.Actor;
using Akka.Cluster.Sharding;
using Akka.Event;
using Workflow.Core.Models;
using Workflow.Engine.Actors;
using Workflow.Engine.Messages;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>
/// Phase 4.4 — the sharded entity of one execution (entity id = execution id). It owns the run's
/// ownership row and is the parent of one <c>WorkflowExecutor</c>.
/// </summary>
/// <remarks>
/// <para>
/// Order matters: the row is created <b>before</b> the executor starts, so a run that is executing always
/// has a row; and the row is removed only after the executor stopped in a terminal state. When the entity
/// stops with the run unfinished (handoff, restart, shutdown) it <b>releases</b> the row (owner =
/// <see cref="ExecutionOwner.Released"/>) and never writes a terminal status: recovery decides.
/// </para>
/// <para>
/// An entity with no run answers status and cancel with "not found" and passivates, as the supervisor does.
/// It passivates a run once the run is over, or parked: stored with only waits left, and owned by nobody. There is
/// no idle passivation.
/// </para>
/// </remarks>
public sealed class ExecutionEntity : ReceiveActor, IWithUnboundedStash
{
    /// <summary>The history error of a run whose executor stopped without finishing on a healthy node.</summary>
    internal const string ExecutorStoppedReason = "The workflow executor stopped unexpectedly, so the run was failed.";

    private readonly ExecutionPlacementServices services;
    private readonly string owner;
    private readonly ILoggingAdapter log = Context.GetLogger();
    private readonly CancellationTokenSource stopping = new();

    private Guid executionId;
    private bool ownsRow;
    private bool neverStarted;
    private bool terminal;
    private string? cancellation;
    private EndState endState;
    private bool counted;

    // A create or claim is in flight: the row may already name this node although ownsRow is still false.
    private bool acquiring;

    // That claim takes a parked run. It goes back to being parked if it can't be started here, and isn't released.
    private bool waking;

    // The executor parked the run; what comes for it now is for whoever has it next.
    private bool parked;
    private readonly List<(object Message, IActorRef Sender)> afterParking = new();

    // The previous owner handed the run over (a planned stop or a moved shard), rather than dying with it.
    private bool recoveredFromRelease;
    private TerminalInfo? terminalInfo;
    private IActorRef? executor;

    /// <summary>Initializes a new instance of the <see cref="ExecutionEntity"/> class.</summary>
    /// <param name="services">The placement services.</param>
    public ExecutionEntity(ExecutionPlacementServices services)
    {
        this.services = services;
        this.owner = ExecutionOwner.For(Akka.Cluster.Cluster.Get(Context.System).SelfUniqueAddress);
        this.Idle();
    }

    /// <inheritdoc/>
    public IStash Stash { get; set; } = null!;

    /// <summary>Creates the props.</summary>
    /// <param name="services">The placement services.</param>
    /// <returns>The props.</returns>
    public static Props Props(ExecutionPlacementServices services) => Akka.Actor.Props.Create(() => new ExecutionEntity(services));

    /// <inheritdoc/>
    protected override SupervisorStrategy SupervisorStrategy() => ExecutorSupervision.CreateStopping(this.log, Context);

    /// <inheritdoc/>
    protected override void PostStop()
    {
        this.stopping.Cancel();
        this.Leave();

        // This node still has the row (the run is unfinished, or its end was not recorded yet): hand it to
        // recovery, which finishes the history of a run that ended and fails or resumes one that did not.
        // The executor (a child) is already stopped, so nothing on this node keeps running it.
        if (this.ownsRow)
        {
            _ = SettleAndReleaseAsync(this.services, this.executionId, this.owner, this.terminalInfo);
            if (!this.terminal)
            {
                this.PublishLeft();
            }
        }
        else if (this.acquiring)
        {
            // The reply of the create or claim will find nobody. If it went through, the row would name a live node
            // that does not run it, and nobody would recover it.
            _ = this.waking ? ReturnAsync(this.services, this.executionId, this.owner) : ReleaseAsync(this.services, this.executionId, this.owner);
        }

        base.PostStop();
    }

    // The run is no longer executing here and no terminal event says so: let this node's gauge know.
    private void PublishLeft()
    {
        try
        {
            Context.System.EventStream.Publish(new ExecutionLeftNode(this.executionId));
        }
        catch (Exception)
        {
            // The system is going down: nothing is counting any more.
        }
    }

    // Stopping before the end of a finished run was recorded: try once more, so recovery doesn't take it for unfinished.
    private static async Task SettleAndReleaseAsync(ExecutionPlacementServices services, Guid id, string owner, TerminalInfo? info)
    {
        try
        {
            await SettleHistoryAsync(services, id, owner, info, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The store is down: recovery decides from what history says.
        }

        await ReleaseAsync(services, id, owner).ConfigureAwait(false);
    }

    // Atomic: true only if the row still names us.
    private static Task<bool> StillOwnedAsync(ExecutionPlacementServices services, Guid id, string owner, CancellationToken token)
        => services.Ownership.TryClaimAsync(id, owner, owner, token);

    // Makes sure history says how the run ended. A terminal status is final: only a run still shown as unfinished gets one.
    // Nor does a node that lost the run write anything: the new owner may still be running it.
    private static async Task SettleHistoryAsync(ExecutionPlacementServices services, Guid id, string owner, TerminalInfo? info, CancellationToken token)
    {
        if (info is null || !await StillOwnedAsync(services, id, owner, token).ConfigureAwait(false))
        {
            return;
        }

        await services.History.EndExecutionAsync(id, info.State, info.At, info.Error, ct: token).ConfigureAwait(false);
    }

    private static async Task ReleaseAsync(ExecutionPlacementServices services, Guid id, string owner)
    {
        try
        {
            await services.Ownership.TryClaimAsync(id, owner, ExecutionOwner.Released).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The store is down: the row keeps this owner and is recovered once this node is gone.
        }
    }

    // Parked again, as if it had never been taken. False when the store is down.
    private static async Task<bool> ReturnAsync(ExecutionPlacementServices services, Guid id, string owner)
    {
        try
        {
            await services.RunWaits!.TryReturnAsync(id, owner).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ── Idle: no run yet ─────────────────────────────────────────────────────────────────────

    private void Idle()
    {
        this.Receive<PlaceExecution>(this.OnPlace);
        this.Receive<RecoverExecution>(this.OnRecover);
        this.Receive<GetWorkflowStatus>(m => this.NotFound(m, passivate: true));
        this.Receive<CancelExecution>(this.OnCancelParked);
        this.Receive<WakeExecution>(m => this.OnWake(m.ExecutionId));
        this.Receive<WaitAnswered>(m => this.OnWake(m.ExecutionId));
    }

    // Passivating is for an entity with nothing to do. One that is finishing has a FailRun or a row removal in
    // flight, whose result it must still receive; whatever it finishes with passivates it.
    private void NotFound(IWorkflowMessage message, bool passivate)
    {
        var id = message switch
        {
            GetWorkflowStatus s => s.ExecutionId,
            CancelExecution c => c.ExecutionId,
            _ => this.executionId,
        };
        this.Sender.Tell(new Status.Failure(new InvalidOperationException($"Execution {id} not found")));
        if (passivate)
        {
            this.Passivate();
        }
    }

    private void Passivate() => Context.Parent.Tell(new Passivate(PoisonPill.Instance));

    // ── Create ──────────────────────────────────────────────────────────────────────────────

    private void OnPlace(PlaceExecution place)
    {
        if (!this.services.Drain.TryEnter())
        {
            // This node is draining and starts no run. The id is on record, so the run can't go elsewhere under
            // another one: the caller asks again, until the shard has moved.
            this.services.Drain.CountPostponed();
            this.Sender.Tell(new StartPostponed(place.ExecutionId));
            this.Passivate();
            return;
        }

        this.counted = true;
        this.executionId = place.ExecutionId;
        var requester = this.Sender;
        var self = this.Self;
        var token = this.stopping.Token;
        var svc = this.services;
        var ownerString = this.owner;
        var definition = place.Create.Definition;

        this.acquiring = true;
        this.Become(this.Creating);

        Task.Run(async () =>
        {
            try
            {
                var created = await svc.Ownership
                    .TryCreateAsync(place.ExecutionId, place.Create.WorkflowId, ownerString, definition.ResumeOnFailover)
                    .ConfigureAwait(false);
                if (!created)
                {
                    return new CreateResult(place, requester, CreateOutcome.Duplicate, null);
                }

                if (token.IsCancellationRequested)
                {
                    // Stopped while creating: the row is ours and there is no run. Take it back.
                    await svc.Ownership.TryRemoveAsync(place.ExecutionId, ownerString).ConfigureAwait(false);
                    return new CreateResult(place, requester, CreateOutcome.Aborted, null);
                }

                return new CreateResult(place, requester, CreateOutcome.Created, null);
            }
            catch (Exception ex)
            {
                // The insert may have gone through before the failure: don't leave a row for a run that never started.
                try
                {
                    await svc.Ownership.TryRemoveAsync(place.ExecutionId, ownerString).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Nothing more to do: a leftover row is recovered (and cleaned up) once this node is gone.
                }

                return new CreateResult(place, requester, CreateOutcome.StoreFailed, ex);
            }
        }).PipeTo(self);
    }

    // The run no longer counts as executing here (it ended, or this entity is going away).
    private void Leave()
    {
        if (this.counted)
        {
            this.counted = false;
            this.services.Drain.Leave();
        }
    }

    private void Creating()
    {
        this.Receive<CreateResult>(this.OnCreated);
        this.ReceiveAny(_ => this.Stash.Stash());
    }

    private static WorkflowInstanceCreated AlreadyStarted(PlaceExecution place)
        => new(place.ExecutionId, place.Create.WorkflowId, AlreadyStarted: true);

    private void OnCreated(CreateResult result)
    {
        this.acquiring = false;
        switch (result.Outcome)
        {
            case CreateOutcome.Duplicate:
                // Asked for twice (a repeated request): it is one run, and somebody has it or recovers it.
                this.log.Info("Execution {0} already has an ownership row; not starting it again", this.executionId);
                result.Requester.Tell(AlreadyStarted(result.Place));
                this.BecomeFinishing();
                this.Passivate();
                return;

            case CreateOutcome.StoreFailed:
                this.log.Error(result.Error, "Could not record ownership of execution {0}; not starting it", this.executionId);
                this.neverStarted = true;
                result.Requester.Tell(new Status.Failure(result.Error!));
                this.BecomeFinishing();
                this.Passivate();
                return;

            case CreateOutcome.Aborted:
                return;
        }

        this.ownsRow = true;
        var create = result.Place.Create;
        try
        {
            var inputs = new Dictionary<string, object?>(create.Inputs.Select(kv => new KeyValuePair<string, object?>(kv.Key, kv.Value)));
            this.StartExecutor(create.Definition, inputs, create.StartOptions, resumeFrom: null);
        }
        catch (Exception ex)
        {
            this.log.Error(ex, "Could not start the executor of execution {0}", this.executionId);
            this.neverStarted = true;
            result.Requester.Tell(new Status.Failure(ex));
            this.BecomeFinishing();
            this.RemoveRow();
            return;
        }

        result.Requester.Tell(new WorkflowInstanceCreated(this.executionId, create.WorkflowId));
        this.executor!.Tell(new StartExecution(this.executionId));
    }

    private void StartExecutor(
        WorkflowDefinition definition,
        Dictionary<string, object?> inputs,
        ExecutionStartOptions? startOptions,
        Models.ExecutionCheckpoint? resumeFrom)
    {
        var svc = this.services;
        var id = this.executionId;
        var ownerString = this.owner;
        var sink = definition.ResumeOnFailover ? this.services.CreateSink(this.owner) : null;
        var props = this.services.ExecutorProps(new ExecutorStart(
            this.executionId,
            definition,
            inputs,
            this.services.ServiceProvider,
            startOptions,
            sink,
            resumeFrom,
            () => StillOwnedAsync(svc, id, ownerString, CancellationToken.None),
            svc.RunWaits is { } waits ? new RunWaits(waits, id, ownerString, svc.Protector, svc.Codec) : null));
        this.executor = Context.ActorOf(props, $"executor-{this.executionId:N}");
        Context.Watch(this.executor);
        this.Become(this.Running);
        this.Stash.UnstashAll();
    }

    // ── Running ─────────────────────────────────────────────────────────────────────────────

    private void Running()
    {
        this.Receive<GetWorkflowStatus>(m => this.executor!.Forward(m));
        this.Receive<ExecutionParked>(_ =>
        {
            this.parked = true;
            this.executor!.Tell(StopParked.Instance);
        });
        this.Receive<CancelExecution>(m =>
        {
            if (this.parked)
            {
                this.afterParking.Add((m, this.Sender));
                return;
            }

            this.cancellation ??= m.Description; // the executor acts on the first one
            this.executor!.Forward(m);
        });
        this.Receive<ExecutionStateChanged>(m =>
        {
            if (m.NewState is ExecutionState.Completed or ExecutionState.Failed or ExecutionState.Cancelled)
            {
                this.MarkTerminal(m.NewState, m.Timestamp, null);
            }
        });
        this.Receive<WorkflowCompleted>(_ => this.MarkTerminal(ExecutionState.Completed, DateTimeOffset.UtcNow, null));
        this.Receive<WorkflowFailed>(m => this.MarkTerminal(
            m.Cancelled ? ExecutionState.Cancelled : ExecutionState.Failed,
            DateTimeOffset.UtcNow,
            m.Cancelled ? this.cancellation ?? "Cancelled" : ExecutionSecrets.For(this.executionId).Text(m.Error.Message)));

        // Only now may a draining node stop waiting for this run: the terminal event comes before the history write.
        this.Receive<ExecutionEndRecorded>(_ => this.SettleThenLeave());
        this.Receive<EndSettled>(_ => this.OnEndSettled());
        this.Receive<PlaceExecution>(m => this.Sender.Tell(AlreadyStarted(m)));
        this.Receive<WaitAnswered>(m =>
        {
            if (this.parked)
            {
                this.afterParking.Add((m, this.Sender));
                return;
            }

            this.executor!.Forward(m);
        });
        this.Receive<WakeExecution>(m =>
        {
            if (this.parked)
            {
                this.afterParking.Add((m, this.Sender)); // else it runs already
            }
        });
        this.Receive<RecoverExecution>(_ => { /* we hold this run: the dead owner's claim is stale */ });
        this.Receive<Terminated>(t =>
        {
            if (t.ActorRef.Equals(this.executor))
            {
                // Terminated is a system message and can overtake the executor's last user messages
                // (the state change that says the run is over). Decide after they were handled.
                this.Self.Tell(ExecutorStopped.Instance);
            }
        });
        this.Receive<ExecutorStopped>(_ =>
        {
            this.executor = null;
            if (this.parked)
            {
                this.LeaveParked();
                return;
            }

            this.BecomeFinishing();
            if (!this.terminal)
            {
                this.ConfirmOwnership();
            }
            else if (this.endState != EndState.Settling)
            {
                this.RemoveRow();
            }

            // else: the end is being settled right now; EndSettled removes the row.
        });

        // Anything else from the executor (progress, pause notices, ...) is of no interest here.
        this.ReceiveAny(_ => { });
    }

    // The run is in the store and nobody has it. Whatever still comes here goes back to the shard, which keeps it for the
    // next entity of this run: this one is on its way out.
    private void LeaveParked()
    {
        this.ownsRow = false;
        this.Leave();
        this.PublishLeft();
        this.Passivate();
        foreach (var (message, sender) in this.afterParking)
        {
            Context.Parent.Tell(message, sender);
        }

        this.afterParking.Clear();
        this.Become(() =>
        {
            this.ReceiveAny(m =>
            {
                if (m is CancelExecution or WakeExecution or WaitAnswered or GetWorkflowStatus or PlaceExecution or RecoverExecution)
                {
                    Context.Parent.Forward(m);
                }
            });
        });
        this.Stash.UnstashAll();
    }

    // What the executor said about how the run ended (the error already redacted), kept so the entity can finish
    // the history itself if the executor's own write failed. Either event may come first; keep what each knows.
    private void MarkTerminal(ExecutionState state, DateTimeOffset at, string? error)
    {
        this.terminal = true;
        this.terminalInfo = new TerminalInfo(state, this.terminalInfo?.At ?? at, error ?? this.terminalInfo?.Error);
    }

    // ── Finishing: the run is over (or never started); only the row is left ───────────────────

    // The run keeps counting for a drain until the entity stops: its history and row are not settled yet.
    private void BecomeFinishing()
    {
        this.Become(() =>
        {
            this.Receive<GetWorkflowStatus>(m => this.NotFound(m, passivate: false));
            this.Receive<CancelExecution>(m => this.NotFound(m, passivate: false));
            this.Receive<PlaceExecution>(m => this.Sender.Tell(this.neverStarted
                ? new Status.Failure(new InvalidOperationException($"Execution {m.ExecutionId} could not be started"))
                : AlreadyStarted(m)));
            this.Receive<FailureWritten>(this.OnFailureWritten);
            this.Receive<OwnershipChecked>(this.OnOwnershipChecked);
            this.Receive<EndSettled>(_ =>
            {
                this.OnEndSettled();
                this.RemoveRow();
            });
            this.Receive<RowSettled>(_ =>
            {
                this.ownsRow = false;
                this.Passivate();
            });
            this.ReceiveAny(_ => { });
        });
        this.Stash.UnstashAll();
    }

    /// <summary>
    /// The executor stopped with no terminal state while this node is healthy (it crashed; node failure never
    /// reaches here). Resuming would repeat the crash, so confirm we still own the row and fail the run.
    /// </summary>
    private void ConfirmOwnership()
    {
        var svc = this.services;
        var id = this.executionId;
        var ownerString = this.owner;
        var token = this.stopping.Token;

        Task.Run(async () =>
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    // Atomic: true only if the row still names us.
                    if (!await svc.Ownership.TryClaimAsync(id, ownerString, ownerString, token).ConfigureAwait(false))
                    {
                        return new OwnershipChecked(null);
                    }

                    var row = await svc.Ownership.GetAsync(id, token).ConfigureAwait(false);
                    var history = await svc.History.GetExecutionAsync(id, token).ConfigureAwait(false);
                    return new OwnershipChecked(new Claimed(true, row, history, null));
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return new OwnershipChecked(null);
                }
                catch (Exception)
                {
                    try
                    {
                        await Task.Delay(svc.Options.Backoff(attempt), token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return new OwnershipChecked(null);
                    }
                }
            }
        }).PipeTo(this.Self);
    }

    private void OnOwnershipChecked(OwnershipChecked checkedOwnership)
    {
        if (checkedOwnership.Claimed is null)
        {
            // Ownership is gone (or we are stopping): the new owner decides. Write nothing.
            this.log.Warning("Execution {0} stopped without a result and this node no longer owns it; leaving it", this.executionId);
            this.ownsRow = false;
            this.PublishLeft();
            this.Passivate();
            return;
        }

        if (checkedOwnership.Claimed.History is { } known && known.State.IsTerminal())
        {
            // The history already says how it ended: only the row is left.
            this.terminal = true;
            this.BecomeFinishing();
            this.RemoveRow();
            return;
        }

        this.log.Error("Execution {0}: the workflow executor stopped unexpectedly; failing the run", this.executionId);
        this.FailRun(checkedOwnership.Claimed, ExecutorStoppedReason, retry: true);
    }

    /// <summary>
    /// The run is over (or never started). Makes sure history says so, then removes the row: the row is the only
    /// thing recovery looks at, so it must not go while history could still say Running. Both steps are retried
    /// with growing backoff until they succeed or the entity stops (<see cref="PostStop"/> then releases the row).
    /// </summary>
    private void RemoveRow()
    {
        var svc = this.services;
        var id = this.executionId;
        var ownerString = this.owner;
        var info = this.endState == EndState.Settled ? null : this.terminalInfo;
        var token = this.stopping.Token;

        Task.Run(async () =>
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await SettleHistoryAsync(svc, id, ownerString, info, token).ConfigureAwait(false);
                    await svc.Ownership.TryRemoveAsync(id, ownerString, token).ConfigureAwait(false);
                    return new RowSettled(null);
                }
                catch (Exception ex)
                {
                    try
                    {
                        await Task.Delay(svc.Options.Backoff(attempt), token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return new RowSettled(ex);
                    }
                }
            }
        }).PipeTo(this.Self);
    }

    /// <summary>The executor's own writes are done; repair the history if they failed, then stop counting the run.</summary>
    private void SettleThenLeave()
    {
        this.endState = EndState.Settling;
        var svc = this.services;
        var id = this.executionId;
        var ownerString = this.owner;
        var info = this.terminalInfo;
        var token = this.stopping.Token;
        Task.Run(async () =>
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await SettleHistoryAsync(svc, id, ownerString, info, token).ConfigureAwait(false);
                    return EndSettled.Instance;
                }
                catch (Exception)
                {
                    try
                    {
                        await Task.Delay(svc.Options.Backoff(attempt), token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return EndSettled.Instance;
                    }
                }
            }
        }).PipeTo(this.Self);
    }

    private void OnEndSettled()
    {
        this.endState = EndState.Settled;
        this.Leave();
    }

    // ── Parked runs ──────────────────────────────────────────────────────────────────────────

    // Nobody executes this run. If it is parked it ends here; anything else is unknown, as before.
    private void OnCancelParked(CancelExecution cancel)
    {
        var requester = this.Sender;
        var svc = this.services;
        var token = this.stopping.Token;
        this.Become(() =>
        {
            this.Receive<ParkedCancelTried>(this.OnCancelParkedTried);
            this.ReceiveAny(_ => this.Stash.Stash());
        });
        Task.Run(async () =>
        {
            for (var attempt = 0; ; attempt++)
            {
                var now = DateTimeOffset.UtcNow;
                try
                {
                    var result = await svc.History.EndExecutionAsync(
                        cancel.ExecutionId, ExecutionState.Cancelled, now, cancel.Description, onlyFrom: ExecutionState.Waiting, ct: token).ConfigureAwait(false);
                    return new ParkedCancelTried(result == EndExecutionResult.Ended, now, cancel, requester);
                }
                catch (Exception)
                {
                    try
                    {
                        await Task.Delay(svc.Options.Backoff(attempt), token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return new ParkedCancelTried(false, now, cancel, requester);
                    }
                }
            }
        }).PipeTo(this.Self);
    }

    private void OnCancelParkedTried(ParkedCancelTried tried)
    {
        if (tried.Ended)
        {
            this.log.Info("Execution {0} was cancelled while it waited", tried.Cancel.ExecutionId);
            new ParkedRunCancelled(tried.Cancel.ExecutionId, tried.Cancel.Description, tried.At).Publish(Context.System.EventStream);
        }
        else
        {
            tried.Requester.Tell(new Status.Failure(new InvalidOperationException($"Execution {tried.Cancel.ExecutionId} not found")));
        }

        this.Become(this.Idle);
        this.Stash.UnstashAll();
        this.Passivate();
    }

    private void OnWake(Guid id)
    {
        if (this.services.RunWaits is not { } waits || !this.services.Drain.TryEnter())
        {
            // Draining: the next scan asks again, until the shard has moved.
            this.Passivate();
            return;
        }

        this.counted = true;
        this.executionId = id;
        var svc = this.services;
        var ownerString = this.owner;
        var token = this.stopping.Token;
        this.acquiring = true;
        this.waking = true;
        this.Become(this.Recovering);

        Task.Run(async () =>
        {
            try
            {
                if (!await waits.TryWakeAsync(id, ownerString).ConfigureAwait(false))
                {
                    return new Claimed(false, null, null, null);
                }

                token.ThrowIfCancellationRequested();
                var row = await svc.Ownership.GetAsync(id).ConfigureAwait(false);
                var history = await svc.History.GetExecutionAsync(id).ConfigureAwait(false);
                return new Claimed(true, row, history, null);
            }
            catch (Exception ex)
            {
                // It may be ours by now without anybody running it. Nobody looks after a run of a live node, so keep
                // trying to put it back; when this entity stops, PostStop tries once more.
                for (var attempt = 0; !await ReturnAsync(svc, id, ownerString).ConfigureAwait(false); attempt++)
                {
                    try
                    {
                        await Task.Delay(svc.Options.Backoff(attempt), token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }

                return new Claimed(false, null, null, ex);
            }
        }).PipeTo(this.Self);
    }

    // ── Recover ─────────────────────────────────────────────────────────────────────────────

    private void OnRecover(RecoverExecution recover)
    {
        if (!this.services.Drain.TryEnter())
        {
            // Draining: this node takes no run, not even a recovered one. The next scan asks again.
            this.Passivate();
            return;
        }

        this.counted = true;
        this.executionId = recover.ExecutionId;
        this.recoveredFromRelease = string.Equals(recover.DeadOwner, ExecutionOwner.Released, StringComparison.Ordinal);
        var svc = this.services;
        var ownerString = this.owner;
        var token = this.stopping.Token;
        this.acquiring = true;
        this.Become(this.Recovering);

        Task.Run(async () =>
        {
            var claimAttempted = false;
            try
            {
                claimAttempted = true;
                if (!await svc.Ownership.TryClaimAsync(recover.ExecutionId, recover.DeadOwner, ownerString).ConfigureAwait(false))
                {
                    return new Claimed(false, null, null, null);
                }

                // From here this node owns the row. Anything that goes wrong must hand it back.
                try
                {
                    // The entity may have stopped while the claim was under way; its own release came too early then.
                    token.ThrowIfCancellationRequested();
                    var row = await svc.Ownership.GetAsync(recover.ExecutionId).ConfigureAwait(false);
                    var history = await svc.History.GetExecutionAsync(recover.ExecutionId).ConfigureAwait(false);
                    return new Claimed(true, row, history, null);
                }
                catch (Exception)
                {
                    await ReleaseAsync(svc, recover.ExecutionId, ownerString).ConfigureAwait(false);
                    throw;
                }
            }
            catch (Exception ex)
            {
                if (claimAttempted)
                {
                    // The claim itself may have gone through before the failure; if so give it back.
                    await ReleaseAsync(svc, recover.ExecutionId, ownerString).ConfigureAwait(false);
                }

                return new Claimed(false, null, null, ex);
            }
        }).PipeTo(this.Self);
    }

    private void Recovering()
    {
        this.Receive<Claimed>(this.OnClaimed);
        this.ReceiveAny(_ => this.Stash.Stash());
    }

    private void OnClaimed(Claimed claimed)
    {
        this.acquiring = false;
        if (!claimed.Ok)
        {
            if (claimed.Error is not null)
            {
                this.log.Warning("Recovery of execution {0} failed: {1}", this.executionId, claimed.Error.Message);
            }

            if (this.waking)
            {
                // It isn't parked any more, or it is again. What came meanwhile (a cancel) is for its next entity.
                this.LeaveParked();
                return;
            }

            // Someone else claimed it, or it is gone: nothing to do.
            this.BecomeFinishing();
            this.Passivate();
            return;
        }

        this.ownsRow = true;
        var plan = this.waking
            ? RecoveryPlanner.DecideWake(this.executionId, claimed.Row, claimed.History, this.services.Protector, this.services.Codec)
            : RecoveryPlanner.Decide(this.executionId, claimed.Row, claimed.History, this.services.Protector, this.services.Codec, this.recoveredFromRelease);
        switch (plan)
        {
            case RecoveryPlan.Resume resume:
                try
                {
                    var checkpoint = resume.Checkpoint;
                    this.log.Info(this.waking ? "Execution {0} goes on after its wait, from checkpoint {1}" : "Resuming execution {0} from checkpoint {1}", this.executionId, checkpoint.Sequence);
                    var inputs = new Dictionary<string, object?>(checkpoint.Inputs);
                    this.StartExecutor(checkpoint.Definition, inputs, checkpoint.StartOptions, checkpoint);
                    this.executor!.Tell(new StartExecution(this.executionId));
                }
                catch (Exception ex)
                {
                    this.log.Error(ex, "Could not resume execution {0}", this.executionId);
                    this.FailRun(claimed, $"{RecoveryPlanner.ReasonPrefix}, and it could not be resumed ({ex.GetType().Name}).");
                }

                return;

            case RecoveryPlan.Fail fail:
                this.FailRun(claimed, fail.Reason);
                return;

            default:
                this.BecomeFinishing();
                this.terminal = true;
                this.RemoveRow();
                return;
        }
    }

    /// <summary>Marks the run Failed in history, tells live viewers, then removes the row. If history can't be written the row is released to be retried.</summary>
    private void FailRun(Claimed claimed, string reason, bool retry = false)
    {
        var svc = this.services;
        var id = this.executionId;
        var ownerString = this.owner;
        var workflowId = claimed.Row?.WorkflowId ?? Guid.Empty;
        var startedAt = claimed.History?.StartedAt;
        var token = this.stopping.Token;
        this.BecomeFinishing();

        Task.Run(async () =>
        {
            var now = DateTimeOffset.UtcNow;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    if (!await StillOwnedAsync(svc, id, ownerString, token).ConfigureAwait(false))
                    {
                        return new FailureWritten(false, now, startedAt, workflowId, reason, new InvalidOperationException("another node took the run over"));
                    }

                    if (await svc.History.EndExecutionAsync(id, ExecutionState.Failed, now, reason).ConfigureAwait(false) == EndExecutionResult.Missing)
                    {
                        await svc.History.CreateExecutionAsync(new ExecutionRecord(id, workflowId, ExecutionState.Failed, now, now, Error: reason)).ConfigureAwait(false);
                    }

                    return new FailureWritten(true, now, startedAt, workflowId, reason, null);
                }
                catch (Exception ex)
                {
                    if (!retry)
                    {
                        await ReleaseAsync(svc, id, ownerString).ConfigureAwait(false);
                        return new FailureWritten(false, now, startedAt, workflowId, reason, ex);
                    }

                    // We still hold the row and the run is over: keep trying until the entity stops (PostStop releases).
                    try
                    {
                        await Task.Delay(svc.Options.Backoff(attempt), token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return new FailureWritten(false, now, startedAt, workflowId, reason, ex);
                    }
                }
            }
        }).PipeTo(this.Self);
    }

    private void OnFailureWritten(FailureWritten written)
    {
        if (!written.Ok)
        {
            this.log.Warning("Could not record the failure of execution {0}; released it for another attempt: {1}", this.executionId, written.Error?.Message);
            this.ownsRow = false;
            this.Passivate();
            return;
        }

        // The same events a run that failed here would have published, so live viewers see the end.
        var duration = written.StartedAt is { } started ? written.Now - started : TimeSpan.Zero;
        var stream = Context.System.EventStream;
        stream.Publish(new ExecutionStateChanged(this.executionId, this.waking ? ExecutionState.Waiting : ExecutionState.Running, ExecutionState.Failed, written.Now));
        stream.Publish(new WorkflowFailed(
            this.executionId,
            new InvalidOperationException(written.Reason),
            duration < TimeSpan.Zero ? TimeSpan.Zero : duration,
            LanguageExt.Option<LanguageExt.HashMap<string, object?>>.None));

        this.terminal = true;
        this.RemoveRow();
    }

    /// <summary>Whether the end of the run is in history for certain.</summary>
    private enum EndState
    {
        Open,
        Settling,
        Settled,
    }

    private enum CreateOutcome
    {
        Created,
        Duplicate,
        StoreFailed,
        Aborted,
    }

    private sealed record CreateResult(PlaceExecution Place, IActorRef Requester, CreateOutcome Outcome, Exception? Error);

    private sealed record Claimed(bool Ok, ExecutionOwnership? Row, ExecutionRecord? History, Exception? Error);

    private sealed record FailureWritten(bool Ok, DateTimeOffset Now, DateTimeOffset? StartedAt, Guid WorkflowId, string Reason, Exception? Error);

    private sealed record ParkedCancelTried(bool Ended, DateTimeOffset At, CancelExecution Cancel, IActorRef Requester);

    private sealed record RowSettled(Exception? Error);

    private sealed record TerminalInfo(ExecutionState State, DateTimeOffset At, string? Error);

    private sealed record OwnershipChecked(Claimed? Claimed);

    private sealed class EndSettled
    {
        public static readonly EndSettled Instance = new();
    }

    private sealed class ExecutorStopped
    {
        public static readonly ExecutorStopped Instance = new();
    }
}
