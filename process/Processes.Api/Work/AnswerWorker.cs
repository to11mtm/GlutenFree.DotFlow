// <copyright file="AnswerWorker.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api.Work;

using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Processes.Core;
using Processes.Store;
using Processes.Types;

/// <summary>What a caller gets when a task has ended.</summary>
/// <param name="TaskId">The task.</param>
/// <param name="Outcome">The outcome, <c>withdrawn</c> or <c>replaced</c>.</param>
/// <param name="Agreed">Whether to go on.</param>
/// <param name="Comment">The reason that was given.</param>
/// <param name="By">Who decided it.</param>
/// <param name="Content">The fingerprint of what they saw.</param>
/// <param name="CorrelationId">The caller's reference.</param>
internal sealed record AnswerForCaller(Guid TaskId, string Outcome, bool Agreed, string? Comment, IReadOnlyList<AnswerForCaller.Who> By, string Content, string? CorrelationId)
{
    /// <summary>Somebody who decided.</summary>
    /// <param name="Person">Who.</param>
    /// <param name="For">For whom, if they stood in for somebody.</param>
    /// <param name="At">When.</param>
    /// <param name="Verified">Whether they had signed in.</param>
    internal sealed record Who(string Person, string? For, DateTimeOffset At, bool Verified);
}

/// <summary>
/// Sends answers to those who asked. Each arrives at least once: if this server dies after sending one, it is sent again. A caller has to take the
/// first and ignore others, as DotFlow does.
/// </summary>
internal sealed class AnswerWorker(ProcessesDatabase database, Settings settings, Bell bell, AnswerAddresses addresses, IHttpClientFactory clients, TimeProvider time, ILogger<AnswerWorker> logger)
    : Worker(settings, bell, logger)
{
    /// <summary>The name of the client. It doesn't follow redirects: they could lead anywhere.</summary>
    public const string Client = "answers";

    /// <summary>The header with the message's id. It is the same for every try.</summary>
    public const string IdHeader = "X-Processes-Message-Id";

    private const int AtOnce = 8;
    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(1);

    private readonly PendingWork work = new(database);

    /// <inheritdoc/>
    public override async Task<int> RunOnceAsync(CancellationToken ct)
    {
        // As many as are sent at once, so that all are done long before they would be handed out again.
        var messages = await this.work.TakeMessagesAsync(TaskMessages.Answer, AtOnce, Keep, time.GetUtcNow(), ct);
        await Task.WhenAll(messages.Select(m => this.SendAsync(m, ct)));
        return messages.Count;
    }

    private async Task SendAsync(OutgoingMessage message, CancellationToken ct)
    {
        var store = new TaskStore(database, message.Tenant);
        if (await store.ReadAsync(message.Task, ct) is not { AnswerTo: { } secret } task)
        {
            await this.work.SentAsync([message.Id], ct);
            return;
        }

        var (result, error) = await this.PostAsync(message, task, addresses.Read(secret), ct);
        var now = time.GetUtcNow();
        if (result is null && Retry.After(message.Attempt, message.CreatedAt, now) is { } again)
        {
            // The address is a secret, so the log has the task instead.
            logger.LogWarning("The answer to task {Task} couldn't be sent: {Error}. Trying again at {Again:u}", message.Task, error, again);
            await this.work.FailedAsync(message.Id, error!, again, ct);
            return;
        }

        // First the note, then the message is done. The other way round, a crash in between would leave a task that nobody knows about.
        result ??= TellResult.GivenUp;
        await store.ChangeAsync(message.Task, t => TaskDecisions.Told(t, result.Value, result == TellResult.GivenUp ? error : null, now), now, ct);
        if (result == TellResult.GivenUp)
        {
            logger.LogError("The answer to task {Task} was given up: {Error}", message.Task, error);
            await this.work.FailedAsync(message.Id, error!, null, ct);
        }
        else
        {
            await this.work.SentAsync([message.Id], ct);
        }
    }

    // What came of it; null: try again.
    private async Task<(TellResult? Result, string? Error)> PostAsync(OutgoingMessage message, StoredTask task, string? address, CancellationToken ct)
    {
        if (address is null)
        {
            return (TellResult.GivenUp, "The address can't be decrypted. Were the server's keys lost?");
        }

        // The settings can have changed since the task was made.
        if (!this.Settings.Answers.Allows(address))
        {
            return (TellResult.GivenUp, "Answers:Allowed doesn't have this address any more.");
        }

        var answer = TaskMessages.Read<AnswerMessage>(message.Json);
        using var request = new HttpRequestMessage(HttpMethod.Post, address)
        {
            Content = JsonContent.Create(new AnswerForCaller(
                answer.TaskId,
                answer.Outcome,
                answer.Agreed,
                answer.Comment,
                [.. answer.By.Select(b => new AnswerForCaller.Who(Names.Of(b.Person), b.For is null ? null : Names.Of(b.For), b.At, b.Verified))],
                answer.Content,
                task.CorrelationId)),
        };
        request.Headers.Add(IdHeader, message.Id.ToString("N"));
        try
        {
            using var response = await clients.CreateClient(Client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var status = (int)response.StatusCode;
            return response.StatusCode switch
            {
                HttpStatusCode.Gone => (TellResult.NobodyWaits, null),
                HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests => (null, $"The caller answered {status}."),
                _ when response.IsSuccessStatusCode => (TellResult.Delivered, null),

                // Whatever is wrong with the address or the answer, sending the same again doesn't help. A server that is down does get better.
                _ when status is >= 300 and < 500 => (TellResult.GivenUp, $"The caller answered {status}."),
                _ => (null, $"The caller answered {status}."),
            };
        }
        catch (HttpRequestException e)
        {
            return (null, $"The caller can't be reached ({e.HttpRequestError}).");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, "The caller took too long.");
        }
    }
}
