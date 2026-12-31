// <copyright file="DueWorker.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api.Work;

using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Processes.Core;
using Processes.Store;
using Processes.Types;

/// <summary>Reminds, asks others when it is late, and looks up again who decides when it is time.</summary>
internal sealed class DueWorker(ProcessesDatabase database, Settings settings, Bell bell, TypeCatalog catalog, TimeProvider time, ILogger<DueWorker> logger) : Worker(settings, bell, logger)
{
    private static readonly TimeSpan Later = TimeSpan.FromHours(1);

    private readonly PendingWork work = new(database);

    /// <inheritdoc/>
    public override async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var due = await this.work.TakeDueAsync(20, TimeSpan.FromMinutes(1), time.GetUtcNow(), ct);
        foreach (var task in due)
        {
            try
            {
                await this.DoAsync(task, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // One task that can't be dealt with must not keep the others waiting.
                logger.LogError(e, "Task {Task} is due, but couldn't be dealt with. Trying again in {Later}", task.Id, Later);
                await this.work.PostponeAsync(task, time.GetUtcNow() + Later, ct);
            }
        }

        if (due.Count > 0)
        {
            this.Bell.Ring();
        }

        return due.Count;
    }

    private async Task DoAsync(DueTask due, CancellationToken ct)
    {
        var (store, now) = (new TaskStore(database, due.Tenant), time.GetUtcNow());
        var ticked = await store.ChangeAsync(due.Id, t => TaskDecisions.Tick(t, now), now, ct);
        if (ticked.Task?.RefreshAt <= now && await store.ReadAsync(due.Id, ct) is { } task)
        {
            try
            {
                if ((await Refresher.RefreshAsync(catalog, database, due.Tenant, task, null, RefreshReason.Schedule, null, now, ct)).Refused is not { } refused)
                {
                    return;
                }

                logger.LogWarning("Who decides about task {Task} couldn't be looked up again: {Why}", due.Id, refused.Text);
            }
            catch (TypeException e)
            {
                logger.LogWarning("Who decides about task {Task} couldn't be looked up again: {Why}", due.Id, e.Message);
            }

            await this.work.PostponeAsync(due, now + Later, ct);
        }
        else if (ticked.Events.Count == 0 && ticked.Task?.NextAt is { } next)
        {
            await this.work.PostponeAsync(due, next, ct);
        }
    }
}
