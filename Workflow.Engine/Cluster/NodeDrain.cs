// <copyright file="NodeDrain.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

/// <summary>
/// Phase 4.4.6 — a node's drain state. Entities count the runs executing on this node; once the node is
/// draining it takes no new run, and <see cref="WhenIdle"/> completes when the last unfinished run is over.
/// A run whose end is recorded in history (and only waits out its terminal grace period) is not counted.
/// </summary>
public sealed class NodeDrain
{
    private readonly object sync = new();
    private readonly TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int active;
    private int redirected;
    private bool draining;

    /// <summary>Gets a value indicating whether this node is draining.</summary>
    public bool IsDraining
    {
        get
        {
            lock (this.sync)
            {
                return this.draining;
            }
        }
    }

    /// <summary>Gets how many unfinished runs are executing on this node.</summary>
    public int Active
    {
        get
        {
            lock (this.sync)
            {
                return this.active;
            }
        }
    }

    /// <summary>Gets how many runs this node passed on to another shard because it was draining.</summary>
    public int Redirected => Volatile.Read(ref this.redirected);

    /// <summary>Gets a task that completes once the node is draining and no unfinished run is left.</summary>
    public Task WhenIdle => this.idle.Task;

    /// <summary>Counts a run starting on this node.</summary>
    /// <returns><c>false</c> (and nothing counted) when the node is draining: the run must go elsewhere.</returns>
    public bool TryEnter()
    {
        lock (this.sync)
        {
            if (this.draining)
            {
                return false;
            }

            this.active++;
            return true;
        }
    }

    /// <summary>Stops counting a run that was counted by <see cref="TryEnter"/>.</summary>
    public void Leave()
    {
        lock (this.sync)
        {
            this.active--;
            this.CompleteIfIdle();
        }
    }

    /// <summary>Counts a run passed on to another shard.</summary>
    public void CountRedirect() => Interlocked.Increment(ref this.redirected);

    /// <summary>Marks the node as draining: from now on it starts no run.</summary>
    /// <returns><see cref="WhenIdle"/>.</returns>
    public Task BeginDrain()
    {
        lock (this.sync)
        {
            this.draining = true;
            this.CompleteIfIdle();
        }

        return this.idle.Task;
    }

    private void CompleteIfIdle()
    {
        if (this.draining && this.active <= 0)
        {
            this.idle.TrySetResult();
        }
    }
}
