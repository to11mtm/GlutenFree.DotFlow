// <copyright file="WriteQueue.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence;

/// <summary>
/// Saves items that arrive at the same time together. After the write queue of the journal in Akka.Persistence.Sql.
/// </summary>
/// <remarks>
/// <para>A call returns when its item is saved, and throws when it isn't, as if the item had been saved alone. So whatever waits for a
/// write still waits for its commit.</para>
/// <para>An item doesn't wait for company: a writer that is free takes what is there. Only while all writers are busy do items gather.
/// Writers run while there is something to do, so there is nothing to stop.</para>
/// <para>When the queue is full, a call waits for space. Dropping the item would lose it.</para>
/// </remarks>
/// <typeparam name="T">What is saved.</typeparam>
public sealed class WriteQueue<T>
{
    private readonly Func<IReadOnlyList<T>, Task> save;
    private readonly Func<T, long> sizeOf;
    private readonly WriteQueueLimits limits;
    private readonly SemaphoreSlim space;
    private readonly Queue<Entry> waiting = new();
    private int writers;

    /// <summary>Initializes a new instance of the <see cref="WriteQueue{T}"/> class.</summary>
    /// <param name="save">
    /// Saves all items or none. It throws a <see cref="BatchRefusedException"/> if it is sure that none is saved and that it is because of
    /// an item; then each is saved by itself. After any other exception, all calls fail: the items may be saved, and must not be saved twice.
    /// </param>
    /// <param name="sizeOf">How big an item is, in the unit of <see cref="WriteQueueLimits.BatchSize"/>.</param>
    /// <param name="limits">The limits.</param>
    public WriteQueue(Func<IReadOnlyList<T>, Task> save, Func<T, long> sizeOf, WriteQueueLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        this.save = save ?? throw new ArgumentNullException(nameof(save));
        this.sizeOf = sizeOf ?? throw new ArgumentNullException(nameof(sizeOf));
        this.limits = limits;
        this.space = new SemaphoreSlim(limits.Capacity, limits.Capacity);
    }

    /// <summary>Saves an item, maybe together with others.</summary>
    /// <param name="item">The item.</param>
    /// <param name="ct">
    /// Cancels this call and no other. An item that no writer has taken yet isn't saved then; one that is being saved may be.
    /// </param>
    /// <returns>A task that ends when the item is saved.</returns>
    public async Task WriteAsync(T item, CancellationToken ct = default)
    {
        await this.space.WaitAsync(ct).ConfigureAwait(false);
        var entry = new Entry(item, this.sizeOf(item), ct);
        var startWriter = false;
        lock (this.waiting)
        {
            this.waiting.Enqueue(entry);
            if (this.writers < this.limits.Writers)
            {
                this.writers++;
                startWriter = true;
            }
        }

        if (startWriter)
        {
            _ = Task.Run(this.RunWriterAsync, CancellationToken.None);
        }

        await entry.Saved.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task RunWriterAsync()
    {
        while (this.TakeBatch() is { } batch)
        {
            var wanted = batch.Where(e => !e.Cancelled.IsCancellationRequested).ToList();
            if (wanted.Count > 0)
            {
                await this.SaveAsync(wanted).ConfigureAwait(false);
            }

            this.space.Release(batch.Count);
        }
    }

    // Null when there is nothing left; the writer is over then.
    private List<Entry>? TakeBatch()
    {
        lock (this.waiting)
        {
            if (this.waiting.Count == 0)
            {
                this.writers--;
                return null;
            }

            // At least one, however big it is.
            var batch = new List<Entry> { this.waiting.Dequeue() };
            var size = batch[0].Size;
            while (batch.Count < this.limits.BatchCount
                && this.waiting.TryPeek(out var next)
                && size + next.Size <= this.limits.BatchSize)
            {
                size += next.Size;
                batch.Add(this.waiting.Dequeue());
            }

            return batch;
        }
    }

    // Never throws: each caller gets its own answer.
    private async Task SaveAsync(IReadOnlyList<Entry> batch)
    {
        try
        {
            await this.save(batch.Select(e => e.Item).ToList()).ConfigureAwait(false);
            foreach (var entry in batch)
            {
                entry.Saved.TrySetResult();
            }
        }
        catch (BatchRefusedException) when (batch.Count > 1)
        {
            // One of them can't be saved. That is no reason to lose the others.
            foreach (var entry in batch)
            {
                await this.SaveAsync(new[] { entry }).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            foreach (var entry in batch)
            {
                entry.Saved.TrySetException(ex);
            }
        }
    }

    private sealed record Entry(T Item, long Size, CancellationToken Cancelled)
    {
        // Continuations run elsewhere, or a caller could keep the writer busy.
        public TaskCompletionSource Saved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
