// <copyright file="RecoveryCoordinator.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

using Akka.Actor;
using Akka.Cluster;
using Akka.Event;
using Workflow.Engine.Messages;
using Workflow.Persistence.Abstractions;

/// <summary>
/// Phase 4.4 — decides which ownership rows are orphaned. Pure bookkeeping over rows and members.
/// </summary>
/// <remarks>
/// A row is orphaned when its owner is <see cref="ExecutionOwner.Released"/>, or is not a current
/// member (full unique address, so a restarted process is another owner). A member that is only
/// unreachable is still a member. A vanished owner counts only after it has been gone for the margin.
/// </remarks>
public sealed class OrphanTracker
{
    private readonly Dictionary<string, DateTimeOffset> absentSince = new(StringComparer.Ordinal);

    /// <summary>Records that <paramref name="owner"/> was removed from the cluster now.</summary>
    /// <param name="owner">The owner string.</param>
    /// <param name="now">The time.</param>
    public void MarkRemoved(string owner, DateTimeOffset now) => this.absentSince.TryAdd(owner, now);

    /// <summary>Picks the rows to recover now.</summary>
    /// <param name="rows">All ownership rows.</param>
    /// <param name="memberOwners">The owner strings of every current member, reachable or not.</param>
    /// <param name="now">The time.</param>
    /// <param name="margin">How long an owner must have been gone.</param>
    /// <returns>The orphaned rows that are due.</returns>
    public IReadOnlyList<ExecutionOwnership> Due(
        IReadOnlyList<ExecutionOwnership> rows,
        IReadOnlySet<string> memberOwners,
        DateTimeOffset now,
        TimeSpan margin)
    {
        var due = new List<ExecutionOwnership>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (string.Equals(row.Owner, ExecutionOwner.Released, StringComparison.Ordinal))
            {
                due.Add(row);
                continue;
            }

            seen.Add(row.Owner);
            if (memberOwners.Contains(row.Owner))
            {
                this.absentSince.Remove(row.Owner);
                continue;
            }

            this.absentSince.TryAdd(row.Owner, now);
            if (now - this.absentSince[row.Owner] >= margin)
            {
                due.Add(row);
            }
        }

        foreach (var gone in this.absentSince.Keys.Where(k => !seen.Contains(k)).ToArray())
        {
            this.absentSince.Remove(gone);
        }

        return due;
    }
}

/// <summary>
/// Phase 4.4 — the cluster singleton (on worker nodes) that finds runs whose owner is gone and asks the
/// shard region to recover them. Triggers: start, a removed member, and a slow timer. It also fails runs that were
/// accepted but that no node ever took, and wakes parked runs whose wait is over.
/// </summary>
/// <remarks>
/// It never acts on an unreachable member. After a removal it waits the down-removal margin first, so a
/// partitioned minority has stopped. Sending a recovery twice is harmless: the entity claims the row with
/// a compare-and-swap, and only the winner does anything.
/// </remarks>
public sealed class RecoveryCoordinator : ReceiveActor
{
    private readonly ExecutionPlacementServices services;
    private readonly IActorRef region;
    private readonly OrphanTracker tracker = new();
    private readonly ILoggingAdapter log = Context.GetLogger();
    private readonly Akka.Cluster.Cluster cluster = Akka.Cluster.Cluster.Get(Context.System);
    private ICancelable? timer;
    private ICancelable? pendingTimer;
    private bool scanning;
    private bool failingPending;
    private ICancelable? wakeTimer;
    private bool findingDue;

    /// <summary>Initializes a new instance of the <see cref="RecoveryCoordinator"/> class.</summary>
    /// <param name="services">The placement services.</param>
    /// <param name="region">The execution shard region.</param>
    public RecoveryCoordinator(ExecutionPlacementServices services, IActorRef region)
    {
        this.services = services;
        this.region = region;

        this.Receive<Scan>(_ => this.StartScan());
        this.Receive<ClusterEvent.MemberRemoved>(this.OnMemberRemoved);
        this.Receive<Listed>(this.OnListed);
        this.Receive<FailNeverStarted>(_ => this.StartFailingNeverStarted());
        this.Receive<NeverStartedFailed>(this.OnNeverStartedFailed);
        this.Receive<FindDue>(_ => this.StartFindingDue());
        this.Receive<DueFound>(this.OnDueFound);
    }

    /// <summary>Creates the props.</summary>
    /// <param name="services">The placement services.</param>
    /// <param name="region">The execution shard region.</param>
    /// <returns>The props.</returns>
    public static Props Props(ExecutionPlacementServices services, IActorRef region)
        => Akka.Actor.Props.Create(() => new RecoveryCoordinator(services, region));

    /// <inheritdoc/>
    protected override void PreStart()
    {
        this.cluster.Subscribe(this.Self, ClusterEvent.SubscriptionInitialStateMode.InitialStateAsEvents, typeof(ClusterEvent.MemberRemoved));
        var interval = this.services.Options.ScanInterval;
        this.timer = Context.System.Scheduler.ScheduleTellRepeatedlyCancelable(interval, interval, this.Self, Scan.Instance, this.Self);

        var pendingInterval = this.services.Options.PendingScanInterval;
        this.pendingTimer = Context.System.Scheduler.ScheduleTellRepeatedlyCancelable(pendingInterval, pendingInterval, this.Self, FailNeverStarted.Instance, this.Self);

        if (this.services.RunWaits is not null)
        {
            var wakeInterval = this.services.Options.WakeScanInterval;
            this.wakeTimer = Context.System.Scheduler.ScheduleTellRepeatedlyCancelable(TimeSpan.Zero, wakeInterval, this.Self, FindDue.Instance, this.Self);
        }

        // The first scan only notes who is missing; the one after the margin acts.
        this.Self.Tell(Scan.Instance);
        this.ScanAfterMargin();
    }

    /// <inheritdoc/>
    protected override void PostStop()
    {
        this.timer?.Cancel();
        this.pendingTimer?.Cancel();
        this.wakeTimer?.Cancel();
        this.cluster.Unsubscribe(this.Self);
    }

    private void ScanAfterMargin()
        => Context.System.Scheduler.ScheduleTellOnce(this.services.Options.DownRemovalMargin + TimeSpan.FromMilliseconds(250), this.Self, Scan.Instance, this.Self);

    private void OnMemberRemoved(ClusterEvent.MemberRemoved removed)
    {
        var owner = ExecutionOwner.For(removed.Member.UniqueAddress);
        this.log.Info("Cluster member {0} was removed; its executions are recovered after {1}", owner, this.services.Options.DownRemovalMargin);
        this.tracker.MarkRemoved(owner, DateTimeOffset.UtcNow);
        this.Self.Tell(Scan.Instance);
        this.ScanAfterMargin();
    }

    private void StartScan()
    {
        if (this.scanning)
        {
            return;
        }

        this.scanning = true;
        var store = this.services.Ownership;
        Task.Run(async () =>
        {
            try
            {
                return new Listed(await store.ListAsync().ConfigureAwait(false), null);
            }
            catch (Exception ex)
            {
                return new Listed(Array.Empty<ExecutionOwnership>(), ex);
            }
        }).PipeTo(this.Self);
    }

    private void OnListed(Listed listed)
    {
        this.scanning = false;
        if (listed.Error is not null)
        {
            this.log.Warning("Could not list execution ownership: {0}", listed.Error.Message);
            return;
        }

        // Every member counts, reachable or not: only a removed member is gone. Read at the end so the view is fresh.
        var members = this.cluster.State.Members.Select(m => ExecutionOwner.For(m.UniqueAddress)).ToHashSet(StringComparer.Ordinal);
        var due = this.tracker.Due(listed.Rows, members, DateTimeOffset.UtcNow, this.services.Options.DownRemovalMargin);
        var limit = Math.Max(1, this.services.Options.MaxRecoveriesPerScan);
        foreach (var row in due.Take(limit))
        {
            this.log.Info("Recovering execution {0} (owner {1})", row.ExecutionId, row.Owner);
            this.region.Tell(new RecoverExecution(row.ExecutionId, row.Owner));
        }

        if (due.Count > limit)
        {
            Context.System.Scheduler.ScheduleTellOnce(TimeSpan.FromSeconds(2), this.Self, Scan.Instance, this.Self);
        }
    }

    // These have no ownership row, so the scan above never sees them: the caller recorded the run, and then no node
    // took it.
    private void StartFailingNeverStarted()
    {
        if (this.failingPending)
        {
            return;
        }

        this.failingPending = true;
        var history = this.services.History;
        var limit = this.services.Options.PendingLimit;
        Task.Run(async () =>
        {
            try
            {
                return new NeverStartedFailed(await LeftBehindRuns.FailNeverStartedAsync(history, limit).ConfigureAwait(false), null);
            }
            catch (Exception ex)
            {
                return new NeverStartedFailed(Array.Empty<Guid>(), ex);
            }
        }).PipeTo(this.Self);
    }

    private void OnNeverStartedFailed(NeverStartedFailed result)
    {
        this.failingPending = false;
        if (result.Error is not null)
        {
            this.log.Warning("Could not look for runs that never started: {0}", result.Error.Message);
        }

        foreach (var id in result.Runs)
        {
            this.log.Warning("Execution {0} was accepted but never started; failed it", id);
        }
    }

    // Whoever stores an answer wakes the run at once. This finds deadlines, and answers whose message got lost.
    private void StartFindingDue()
    {
        if (this.findingDue)
        {
            return;
        }

        this.findingDue = true;
        var waits = this.services.RunWaits!;
        var limit = Math.Max(1, this.services.Options.MaxRecoveriesPerScan);
        Task.Run(async () =>
        {
            try
            {
                return new DueFound(await waits.FindDueAsync(DateTimeOffset.UtcNow, limit).ConfigureAwait(false), null);
            }
            catch (Exception ex)
            {
                return new DueFound(Array.Empty<Guid>(), ex);
            }
        }).PipeTo(this.Self);
    }

    private void OnDueFound(DueFound found)
    {
        this.findingDue = false;
        if (found.Error is not null)
        {
            this.log.Warning("Could not look for runs whose wait is over: {0}", found.Error.Message);
        }

        foreach (var id in found.Runs)
        {
            this.region.Tell(new WakeExecution(id));
        }
    }

    private sealed record DueFound(IReadOnlyList<Guid> Runs, Exception? Error);

    private sealed class FindDue
    {
        public static readonly FindDue Instance = new();
    }

    private sealed record NeverStartedFailed(IReadOnlyList<Guid> Runs, Exception? Error);

    private sealed class FailNeverStarted
    {
        public static readonly FailNeverStarted Instance = new();
    }

    private sealed record Listed(IReadOnlyList<ExecutionOwnership> Rows, Exception? Error);

    private sealed class Scan
    {
        public static readonly Scan Instance = new();
    }
}
