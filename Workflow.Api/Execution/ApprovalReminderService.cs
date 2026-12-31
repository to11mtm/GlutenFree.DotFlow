// <copyright file="ApprovalReminderService.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Execution;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Workflow.Modules.Builtin.Flow;
using Workflow.Persistence.Abstractions;

/// <summary>Asks again when an approval has no answer after the time that its workflow says. The run isn't woken for that.</summary>
/// <remarks>
/// Every server looks; the store gives each reminder to one of them. If that one dies, or the other side can't be reached, it is due again
/// after the lease. The message has the id of the first one, so a second copy does no harm.
/// </remarks>
public sealed class ApprovalReminderService : BackgroundService
{
    /// <summary>How long a reminder belongs to the server that took it, and the pause before the next attempt.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    private const int BatchSize = 20;

    private readonly IRunWaitStore waits;
    private readonly Approvals approvals;
    private readonly IServiceProvider services;
    private readonly ILogger<ApprovalReminderService> logger;
    private readonly ApprovalModule asker = new();

    /// <summary>Initializes a new instance of the <see cref="ApprovalReminderService"/> class.</summary>
    /// <param name="waits">The waits.</param>
    /// <param name="approvals">Reads what to send.</param>
    /// <param name="services">For the HTTP request.</param>
    /// <param name="logger">The logger.</param>
    public ApprovalReminderService(IRunWaitStore waits, Approvals approvals, IServiceProvider services, ILogger<ApprovalReminderService> logger)
    {
        this.waits = waits;
        this.approvals = approvals;
        this.services = services;
        this.logger = logger;
    }

    /// <summary>Gets or sets the pause between looks.</summary>
    public TimeSpan Pause { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Sends the reminders that are due.</summary>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether there may be more.</returns>
    public async Task<bool> SendDueAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        var due = await this.waits.TakeRemindersAsync(now, Lease, BatchSize, ct).ConfigureAwait(false);
        await Task.WhenAll(due.Select(r => this.SendAsync(r, ct))).ConfigureAwait(false);
        return due.Count == BatchSize;
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var more = false;
            try
            {
                more = await this.SendDueAsync(DateTimeOffset.UtcNow, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                this.logger.LogWarning(ex, "Could not look for approvals to ask about again; trying again");
            }

            if (!more)
            {
                await Task.Delay(this.Pause, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private async Task SendAsync(Reminder reminder, CancellationToken ct)
    {
        try
        {
            var problem = await this.asker.AskAgainAsync(
                this.services, this.logger, reminder.ExecutionId, reminder.NodeId, this.approvals.ReadReminder(reminder.Request), ct).ConfigureAwait(false);
            if (problem is not null)
            {
                this.logger.LogWarning("Approval {NodeId} of run {ExecutionId} has no answer yet, and could not be asked for again. Next attempt in {Pause}: {Problem}", reminder.NodeId, reminder.ExecutionId, Lease, problem);
                return;
            }

            await this.waits.EndReminderAsync(reminder.ExecutionId, reminder.NodeId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            this.logger.LogWarning(ex, "Approval {NodeId} of run {ExecutionId} could not be asked for again. Next attempt in {Pause}", reminder.NodeId, reminder.ExecutionId, Lease);
        }
    }
}
