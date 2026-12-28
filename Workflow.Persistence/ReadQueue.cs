// <copyright file="ReadQueue.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence;

/// <summary>
/// Reads what is asked for at the same time with one query. The counterpart of <see cref="WriteQueue{T}"/>, after an idea for the snapshot
/// store of Akka.Persistence.Sql.
/// </summary>
/// <remarks>
/// <para><b>It isn't a cache.</b> A call only joins a query that hasn't started yet, so it sees everything that was saved before it.</para>
/// <para>A call doesn't wait for company: a reader that is free takes what is there. Only while all readers are busy do calls gather.
/// Readers run while there is something to do, so there is nothing to stop.</para>
/// <para>Calls with the same key get the same object, so it must not be changed.</para>
/// </remarks>
/// <typeparam name="TKey">What is asked for.</typeparam>
/// <typeparam name="TRow">What the database has for a key.</typeparam>
/// <typeparam name="TValue">What the caller gets.</typeparam>
public sealed class ReadQueue<TKey, TRow, TValue>
    where TKey : notnull
    where TRow : class
{
    private readonly Func<IReadOnlyList<TKey>, Task<IReadOnlyDictionary<TKey, TRow>>> read;
    private readonly Func<TRow?, TValue> convert;
    private readonly int maxReaders;
    private readonly int maxKeys;
    private readonly Dictionary<TKey, TaskCompletionSource<TValue>> waiting = new();
    private readonly Queue<TKey> order = new();
    private int readers;

    /// <summary>Initializes a new instance of the <see cref="ReadQueue{TKey, TRow, TValue}"/> class.</summary>
    /// <param name="read">Reads some keys, each named once. It leaves out those for which there is nothing.</param>
    /// <param name="convert">
    /// Makes the answer, from <c>null</c> if there is nothing. If it throws, only the calls with this key fail.
    /// </param>
    /// <param name="maxReaders">How many queries run at the same time. Each uses a connection.</param>
    /// <param name="maxKeys">The most keys in a query.</param>
    public ReadQueue(Func<IReadOnlyList<TKey>, Task<IReadOnlyDictionary<TKey, TRow>>> read, Func<TRow?, TValue> convert, int maxReaders, int maxKeys)
    {
        this.read = read ?? throw new ArgumentNullException(nameof(read));
        this.convert = convert ?? throw new ArgumentNullException(nameof(convert));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxReaders, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxKeys, 1);
        this.maxReaders = maxReaders;
        this.maxKeys = maxKeys;
    }

    /// <summary>Reads a key, maybe together with others.</summary>
    /// <param name="key">The key.</param>
    /// <param name="ct">Cancels this call and no other.</param>
    /// <returns>The answer.</returns>
    public Task<TValue> ReadAsync(TKey key, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<TValue>(ct);
        }

        TaskCompletionSource<TValue>? answer;
        var startReader = false;
        lock (this.waiting)
        {
            if (!this.waiting.TryGetValue(key, out answer))
            {
                // Continuations run elsewhere, or a caller could keep the reader busy.
                answer = new TaskCompletionSource<TValue>(TaskCreationOptions.RunContinuationsAsynchronously);
                this.waiting.Add(key, answer);
                this.order.Enqueue(key);
                if (this.readers < this.maxReaders)
                {
                    this.readers++;
                    startReader = true;
                }
            }
        }

        if (startReader)
        {
            _ = Task.Run(this.RunReaderAsync, CancellationToken.None);
        }

        return answer.Task.WaitAsync(ct);
    }

    private async Task RunReaderAsync()
    {
        while (this.TakeBatch() is { } batch)
        {
            await this.AnswerAsync(batch).ConfigureAwait(false);
        }
    }

    // Null when there is nothing left; the reader is over then. Nobody can join what is taken: its query is about to start.
    private Dictionary<TKey, TaskCompletionSource<TValue>>? TakeBatch()
    {
        lock (this.waiting)
        {
            if (this.order.Count == 0)
            {
                this.readers--;
                return null;
            }

            var batch = new Dictionary<TKey, TaskCompletionSource<TValue>>();
            while (batch.Count < this.maxKeys && this.order.TryDequeue(out var key))
            {
                this.waiting.Remove(key, out var answer);
                batch.Add(key, answer!);
            }

            return batch;
        }
    }

    // Never throws, and leaves no call without an answer.
    private async Task AnswerAsync(Dictionary<TKey, TaskCompletionSource<TValue>> batch)
    {
        IReadOnlyDictionary<TKey, TRow> rows;
        try
        {
            rows = await this.read(batch.Keys.ToList()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            foreach (var answer in batch.Values)
            {
                Fail(answer, ex);
            }

            return;
        }

        foreach (var (key, answer) in batch)
        {
            try
            {
                answer.TrySetResult(this.convert(rows.GetValueOrDefault(key)));
            }
            catch (Exception ex)
            {
                Fail(answer, ex);
            }
        }
    }

    private static void Fail(TaskCompletionSource<TValue> answer, Exception ex)
    {
        answer.TrySetException(ex);
        _ = answer.Task.Exception; // looked at: all who asked may have given up, and that is no unobserved exception
    }
}
