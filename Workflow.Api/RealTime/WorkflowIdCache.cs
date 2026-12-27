// <copyright file="WorkflowIdCache.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.RealTime;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

/// <summary>
/// Which workflow a run belongs to, for the runs that send events. A run stays for a short grace after its end (a late event
/// still finds it); one that never ends goes after an idle hour.
/// </summary>
/// <remarks>
/// Both lists are in the order in which their runs expire, because all runs in a list stay equally long and one that is used
/// again moves to the end. So a clean-up looks only at what it removes, and not at all runs for every run that ends.
/// Only the bridge's consumer may change it; <see cref="Count"/> can be read by anyone.
/// </remarks>
internal sealed class WorkflowIdCache
{
    /// <summary>How long a run stays without an event.</summary>
    internal static readonly TimeSpan IdleTtl = TimeSpan.FromHours(1);

    /// <summary>How long a run stays after its end.</summary>
    internal static readonly TimeSpan FinishedGrace = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<Guid, LinkedListNode<Entry>> entries = new();
    private readonly LinkedList<Entry> running = new();
    private readonly LinkedList<Entry> finished = new();

    /// <summary>Gets how many runs are cached.</summary>
    public int Count => this.entries.Count;

    /// <summary>Gets how many runs wait for their clean-up. The same as <see cref="Count"/>, or something was left behind.</summary>
    internal int ListedCount => this.running.Count + this.finished.Count;

    /// <summary>Finds the workflow of a run. A run that hasn't ended stays for another hour.</summary>
    public bool TryGet(Guid executionId, DateTimeOffset now, out Guid workflowId)
    {
        if (!this.entries.TryGetValue(executionId, out var node))
        {
            workflowId = default;
            return false;
        }

        if (node.List == this.running)
        {
            this.MoveToEnd(node, this.running, now + IdleTtl);
        }

        workflowId = node.Value.WorkflowId;
        return true;
    }

    /// <summary>Remembers a run that wasn't found.</summary>
    public void Add(Guid executionId, Guid workflowId, DateTimeOffset now)
    {
        var node = new LinkedListNode<Entry>(new Entry(executionId, workflowId) { ExpiresAt = now + IdleTtl });
        if (this.entries.TryAdd(executionId, node))
        {
            this.running.AddLast(node);
        }
    }

    /// <summary>A run ended: it stays for its grace, and everything that has expired goes.</summary>
    public void Finish(Guid executionId, DateTimeOffset now)
    {
        if (this.entries.TryGetValue(executionId, out var node))
        {
            this.MoveToEnd(node, this.finished, now + FinishedGrace);
        }

        this.RemoveExpired(this.running, now);
        this.RemoveExpired(this.finished, now);
    }

    private void MoveToEnd(LinkedListNode<Entry> node, LinkedList<Entry> list, DateTimeOffset expiresAt)
    {
        node.List!.Remove(node);
        node.Value.ExpiresAt = expiresAt;
        list.AddLast(node);
    }

    private void RemoveExpired(LinkedList<Entry> list, DateTimeOffset now)
    {
        while (list.First is { } first && first.Value.ExpiresAt <= now)
        {
            list.RemoveFirst();
            this.entries.TryRemove(first.Value.ExecutionId, out _);
        }
    }

    private sealed class Entry(Guid executionId, Guid workflowId)
    {
        public Guid ExecutionId { get; } = executionId;

        public Guid WorkflowId { get; } = workflowId;

        public DateTimeOffset ExpiresAt { get; set; }
    }
}
