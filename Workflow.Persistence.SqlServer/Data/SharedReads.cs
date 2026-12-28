// <copyright file="SharedReads.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data;

using Microsoft.Data.SqlClient;

/// <summary>A <see cref="ReadQueue{TKey, TRow, TValue}"/> that also works where reading waits for writing.</summary>
/// <remarks>
/// <para>Without <c>READ_COMMITTED_SNAPSHOT</c>, one row that somebody is changing would hold up a query, all that share it, and one of the few
/// readers. As soon as each reader has met such a row, nobody could read anything: measured, 12 locked rows of 2,000 were enough.</para>
/// <para>So a shared query never waits for a lock. If it meets one, each of its keys is read by itself and outside the queue, and only those who
/// asked for the locked row wait. With the setting on there is nothing to meet, so nobody has to know which it is.</para>
/// </remarks>
/// <typeparam name="TKey">What is asked for.</typeparam>
/// <typeparam name="TRow">What the database has for a key.</typeparam>
/// <typeparam name="TValue">What the caller gets.</typeparam>
internal sealed class SharedReads<TKey, TRow, TValue>
    where TKey : notnull
    where TRow : class
{
    private const int LockNotAvailable = 1222;

    // Measured with 128 readers, also beside saves and with the setting on and off: this was always the best or close to it.
    private const int Readers = 8;
    private const int Keys = 10;

    private readonly Func<IReadOnlyList<TKey>, bool, Task<IReadOnlyDictionary<TKey, TRow>>> read;
    private readonly Func<TRow?, TValue> convert;
    private readonly ReadQueue<TKey, Task<TValue>, Task<TValue>> queue;

    /// <summary>Initializes a new instance of the <see cref="SharedReads{TKey, TRow, TValue}"/> class.</summary>
    /// <param name="read">
    /// Reads some keys, and leaves out those for which there is nothing. If told not to wait, every table in it needs <c>NOWAIT</c>. It also
    /// needs <c>FORCESEEK</c>: SQL Server scans a small table even for one key, 2019 more readily than 2022, and then meets the locks of all rows.
    /// </param>
    /// <param name="convert">Makes the answer, from <c>null</c> if there is nothing. If it throws, only the calls with this key fail.</param>
    public SharedReads(Func<IReadOnlyList<TKey>, bool, Task<IReadOnlyDictionary<TKey, TRow>>> read, Func<TRow?, TValue> convert)
    {
        this.read = read;
        this.convert = convert;
        this.queue = new ReadQueue<TKey, Task<TValue>, Task<TValue>>(this.ReadTogetherAsync, answer => answer!, Readers, Keys);
    }

    /// <summary>Reads a key, maybe together with others.</summary>
    /// <param name="key">The key.</param>
    /// <param name="ct">Cancels this call and no other.</param>
    /// <returns>The answer.</returns>
    public async Task<TValue> ReadAsync(TKey key, CancellationToken ct)
    {
        var answer = await this.queue.ReadAsync(key, ct).ConfigureAwait(false);
        return await answer.WaitAsync(ct).ConfigureAwait(false);
    }

    // Answers for all keys. Those that have to wait are still under way; the queue doesn't wait for them.
    private async Task<IReadOnlyDictionary<TKey, Task<TValue>>> ReadTogetherAsync(IReadOnlyList<TKey> keys)
    {
        try
        {
            var rows = await this.read(keys, false).ConfigureAwait(false);
            return keys.ToDictionary(key => key, key => Observed(this.AnswerAsync(rows.GetValueOrDefault(key))));
        }
        catch (SqlException ex) when (ex.Number == LockNotAvailable)
        {
            return keys.ToDictionary(key => key, key => Observed(this.ReadAloneAsync(key)));
        }
    }

    private async Task<TValue> ReadAloneAsync(TKey key)
        => this.convert((await this.read(new[] { key }, true).ConfigureAwait(false)).GetValueOrDefault(key));

#pragma warning disable CS1998 // async so that an exception is in the answer of this key
    private async Task<TValue> AnswerAsync(TRow? row) => this.convert(row);
#pragma warning restore CS1998

    // All who asked may have given up, and that is no unobserved exception.
    private static Task<TValue> Observed(Task<TValue> answer)
    {
        _ = answer.ContinueWith(a => _ = a.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return answer;
    }
}
