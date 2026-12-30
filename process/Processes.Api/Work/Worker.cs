// <copyright file="Worker.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api.Work;

using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Wakes the workers of this server at once, instead of when they look next. Only to be quick: nothing depends on it.</summary>
internal sealed class Bell
{
    private volatile TaskCompletionSource ring = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets what is finished when somebody rings after this was asked for.</summary>
    public Task Next => this.ring.Task;

    public void Ring() => Interlocked.Exchange(ref this.ring, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
}

/// <summary>Does work again and again. An error stops nothing: it is logged, and tried again after a pause that grows.</summary>
internal abstract class Worker(Settings settings, Bell bell, ILogger logger) : BackgroundService
{
    private static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(1);

    /// <summary>Gets the settings.</summary>
    protected Settings Settings => settings;

    /// <summary>Gets what wakes the workers.</summary>
    protected Bell Bell => bell;

    /// <summary>Does what there is to do now.</summary>
    /// <param name="ct">Stops it.</param>
    /// <returns>How much there was; 0: nothing, so it can wait.</returns>
    public abstract Task<int> RunOnceAsync(CancellationToken ct);

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Works)
        {
            return;
        }

        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            var next = bell.Next;
            var pause = settings.WorkEvery;
            try
            {
                if (await this.RunOnceAsync(stoppingToken) > 0)
                {
                    failures = 0;
                    continue;
                }

                failures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // Whatever goes wrong with one piece of work must not end all of it
            catch (Exception e)
#pragma warning restore CA1031
            {
                pause = TimeSpan.FromSeconds(Math.Min(LongestPause.TotalSeconds, 2 * Math.Pow(2, Math.Min(failures++, 6))));
                next = Task.Delay(Timeout.Infinite, stoppingToken);
                logger.LogError(e, "{Worker} failed. Trying again in {Pause}", this.GetType().Name, pause);
            }

            await Task.WhenAny(next, Task.Delay(pause, stoppingToken));
        }
    }
}

/// <summary>When to try again.</summary>
internal static class Retry
{
    /// <summary>How long it is tried.</summary>
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromDays(7);

    /// <summary>Says when to try again.</summary>
    /// <param name="attempt">Which try failed, from 1.</param>
    /// <param name="since">Since when it waits.</param>
    /// <param name="now">The time.</param>
    /// <returns>When; <c>null</c>: it was tried long enough.</returns>
    public static DateTimeOffset? After(int attempt, DateTimeOffset since, DateTimeOffset now)
    {
        // 5 seconds, then twice as long each time, up to an hour.
        var next = now + TimeSpan.FromSeconds(Math.Min(3600, 5 * Math.Pow(2, Math.Min(attempt - 1, 20))));
        return next - since > GiveUpAfter ? null : next;
    }
}
