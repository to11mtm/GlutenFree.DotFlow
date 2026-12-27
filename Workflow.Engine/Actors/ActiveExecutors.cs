// <copyright file="ActiveExecutors.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Actors;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Akka.Actor;

/// <summary>
/// The executors a supervisor has, found by execution id and by actor. Finished executors stay for a while, so on a busy
/// server there are very many: nothing that happens once per run may go through all of them.
/// </summary>
/// <remarks>
/// An actor reference is more than its name: when a parked run is continued, its new executor has the same name as the old
/// one and is still another actor. So the end of the old one never removes the new one.
/// </remarks>
internal sealed class ActiveExecutors : IEnumerable<KeyValuePair<Guid, IActorRef>>
{
    private readonly Dictionary<Guid, IActorRef> byExecution = new();
    private readonly Dictionary<IActorRef, Guid> byActor = new();

    /// <summary>Gets how many executions have an executor.</summary>
    public int Count => this.byExecution.Count;

    /// <summary>Gets how many actors are known. The same as <see cref="Count"/>, or something was left behind.</summary>
    public int ActorCount => this.byActor.Count;

    public bool Contains(Guid executionId) => this.byExecution.ContainsKey(executionId);

    public bool TryGet(Guid executionId, [MaybeNullWhen(false)] out IActorRef executor) => this.byExecution.TryGetValue(executionId, out executor);

    /// <summary>Remembers the executor of an execution, in place of an earlier one.</summary>
    public void Set(Guid executionId, IActorRef executor)
    {
        if (this.byExecution.TryGetValue(executionId, out var earlier))
        {
            this.byActor.Remove(earlier);
        }

        this.byExecution[executionId] = executor;
        this.byActor[executor] = executionId;
    }

    /// <summary>Forgets an executor that stopped, and tells whose it was.</summary>
    public bool TryRemove(IActorRef executor, out Guid executionId)
        => this.byActor.Remove(executor, out executionId) && this.byExecution.Remove(executionId);

    public void Clear()
    {
        this.byExecution.Clear();
        this.byActor.Clear();
    }

    public IEnumerator<KeyValuePair<Guid, IActorRef>> GetEnumerator() => this.byExecution.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();
}
