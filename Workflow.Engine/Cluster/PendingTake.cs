// <copyright file="PendingTake.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

/// <summary>
/// A run that is being taken in the background for an actor that can be stopped meanwhile. If it is, somebody has to hand the
/// run back: the task, if it is still at it, otherwise whoever stops the actor. Exactly one of them, because the next
/// actor of this run can be on the same server, and the store can't tell it from this one: a second hand-back would take
/// the run away from it while it runs.
/// </summary>
internal sealed class PendingTake
{
    private const int UnderWay = 0;
    private const int Owned = 1;
    private const int NotOwned = 2;
    private const int Abandoned = 3;

    private int state = UnderWay;

    /// <summary>The task is done.</summary>
    /// <param name="owned">Whether the run was taken.</param>
    /// <returns><c>false</c> when the actor has stopped: the task hands the run back.</returns>
    public bool Finish(bool owned) => Interlocked.CompareExchange(ref this.state, owned ? Owned : NotOwned, UnderWay) == UnderWay;

    /// <summary>The actor stops without having heard from the task.</summary>
    /// <returns><c>true</c> when the run was taken and nobody else will hand it back.</returns>
    public bool Abandon() => Interlocked.CompareExchange(ref this.state, Abandoned, UnderWay) == Owned;
}
