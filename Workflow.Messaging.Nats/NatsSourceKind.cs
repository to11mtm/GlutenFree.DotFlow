// <copyright file="NatsSourceKind.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Messaging.Nats;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

/// <summary>
/// Messages from a JetStream stream. All servers share one durable consumer, so each message goes to one of them, and NATS remembers what was
/// confirmed while no server runs.
/// </summary>
public sealed class NatsSourceKind : IReceivedSourceKind
{
    /// <summary>The header with the sender's id of a message.</summary>
    internal const string IdHeader = "nats-msg-id";

    private const string Stream = "stream";
    private const string Subject = "subject";
    private const string Consumer = "consumer";
    private const string StartWith = "startWith";
    private const string OnlyNew = "new";
    private const int ConsumerNotFound = 10014;
    private const int LongestName = 200;

    // Each has at most one message, so a server that stops keeps few others waiting.
    private const int Workers = 8;

    private static readonly TimeSpan ForConfirming = TimeSpan.FromSeconds(10);

    /// <summary>Gets how long NATS waits for a confirmation before it delivers a message again. For consumers that DotFlow creates.</summary>
    public TimeSpan AckWait { get; init; } = TimeSpan.FromMinutes(1);

    /// <inheritdoc/>
    public string Kind => NatsConnectionKind.Name;

    /// <inheritdoc/>
    public string Label => "NATS JetStream";

    /// <inheritdoc/>
    public string? Help => "These messages have no signature. Everybody who may publish to the subject can start and answer what uses this source, so NATS's own permissions are the protection.";

    /// <inheritdoc/>
    public string? ConnectionKind => NatsConnectionKind.Name;

    /// <inheritdoc/>
    public IReadOnlyList<KindField> Fields { get; } = new KindField[]
    {
        new(Stream, "Stream") { Required = true, Example = "ORDERS", Help = "It has to exist. DotFlow doesn't create streams." },
        new(Subject, "Subject") { Example = "orders.>", Help = "Empty: everything in the stream. In rules, headers['nats-subject'] says which one it was." },
        new(Consumer, "Durable consumer")
        {
            Example = "dotflow-orders",
            Help = "Empty: dotflow- and the name of the source. All servers of one DotFlow share it. Another DotFlow on the same stream needs another name, or each gets only some of the messages.",
        },
        new(StartWith, "When the consumer is new, begin with")
        {
            Choices = new FieldChoice[] { new("all", "Everything that is in the stream"), new(OnlyNew, "Messages that come from now on") },
        },
    };

    /// <inheritdoc/>
    public string? IdFrom(KindSettings settings) => null;

    /// <inheritdoc/>
    public string PlaceOf(string source, KindSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return $"{settings[Stream]}/{ConsumerOf(source, settings)}";
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> ProblemsOf(KindSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var problems = new List<string>();
        foreach (var (field, label) in new[] { (Stream, "stream"), (Consumer, "consumer") })
        {
            if (settings[field] is { } name && (name.Length > LongestName || name.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '.' or '*' or '>' or '/' or '\\')))
            {
                problems.Add($"The name of a {label} has at most {LongestName} characters, and no spaces, dots, slashes, * or >.");
            }
        }

        if (settings[Subject] is { } subject && SubjectProblem(subject, wildcards: true) is { } problem)
        {
            problems.Add(problem);
        }

        return problems;
    }

    /// <inheritdoc/>
    public async Task ReceiveAsync(ReceiverContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        await using var connection = await NatsLink.OpenAsync(context.Connection!, "DotFlow source " + context.Source, ct).ConfigureAwait(false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? problem = null;

        // The host connects again and shows what happened. The library would do so as well, but without saying anything.
        connection.ConnectionDisconnected += (_, e) =>
        {
            Interlocked.CompareExchange(ref problem, new MessagingException("The connection to NATS was lost."), null);
            return new ValueTask(stop.CancelAsync());
        };

        try
        {
            var consumer = await this.ConsumerAsync(new NatsJSContext(connection), context, ct).ConfigureAwait(false);
            context.Listening();
            await Task.WhenAll(Enumerable.Range(0, Workers).Select(async _ =>
            {
                try
                {
                    await WorkAsync(consumer, context, stop.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // All stop together, and the first one says why.
                    Interlocked.CompareExchange(ref problem, ex, null);
                    await stop.CancelAsync().ConfigureAwait(false);
                }
            })).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw NatsLink.Explain(problem ?? ex, connection.ServerInfo);
        }

        ct.ThrowIfCancellationRequested();
        throw NatsLink.Explain(problem ?? new MessagingException("The connection to NATS was lost."));
    }

    /// <summary>Says what is wrong with a subject.</summary>
    /// <param name="subject">The subject.</param>
    /// <param name="wildcards">Whether it can stand for several.</param>
    /// <returns>A sentence; <c>null</c>: nothing.</returns>
    internal static string? SubjectProblem(string subject, bool wildcards)
    {
        var parts = subject.Split('.');
        if (subject.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || parts.Any(p => p.Length == 0))
        {
            return $"'{subject}' can't be a subject. It looks like orders.created: no spaces, and something between the dots.";
        }

        var wild = parts.Where(p => p is "*" or ">").ToList();
        return !wildcards && wild.Count > 0 ? $"'{subject}' stands for several subjects. Name one."
            : wild.Contains(">") && parts[^1] != ">" ? "> can only be at the end of a subject."
            : null;
    }

    private static string ConsumerOf(string source, KindSettings settings)
        => settings[Consumer] ?? "dotflow-" + source.Replace('.', '-');

    private static async Task WorkAsync(INatsJSConsumer consumer, ReceiverContext context, CancellationToken stop)
    {
        var options = new NatsJSNextOpts { Expires = TimeSpan.FromSeconds(30), IdleHeartbeat = TimeSpan.FromSeconds(10) };
        while (!stop.IsCancellationRequested)
        {
            if (await consumer.NextAsync<byte[]>(opts: options, cancellationToken: stop).ConfigureAwait(false) is { } message)
            {
                await TakeAsync(consumer, message, context).ConfigureAwait(false);
            }
            else
            {
                // Nothing came. Somebody can also have deleted the consumer, and that isn't said.
                await consumer.RefreshAsync(stop).ConfigureAwait(false);
            }
        }
    }

    // Once begun, it is finished also when the source is stopped. Whatever goes wrong with confirming, the message comes again and finds what it did.
    private static async Task TakeAsync(INatsJSConsumer consumer, INatsJSMsg<byte[]> message, ReceiverContext context)
    {
        var incoming = Read(message);
        var handling = context.HandleAsync(incoming);
        try
        {
            var often = consumer.Info.Config.AckWait / 3;
            while (often > TimeSpan.Zero && await Task.WhenAny(handling, Task.Delay(often)).ConfigureAwait(false) != handling)
            {
                await message.AckProgressAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is NatsException or OperationCanceledException or ObjectDisposedException)
        {
            context.Logger.LogDebug(ex, "NATS could not be told that a message of {Source} takes longer", context.Source);
        }

        var verdict = await handling.ConfigureAwait(false);
        using var limit = new CancellationTokenSource(ForConfirming);
        try
        {
            await (verdict == MessageVerdict.Later
                ? message.NakAsync(new AckOpts { NakDelay = ReceiverContext.PauseBefore(incoming.Attempt) }, limit.Token)
                : message.AckAsync(new AckOpts { DoubleAck = true }, limit.Token)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NatsException or OperationCanceledException or ObjectDisposedException)
        {
            context.Logger.LogDebug(ex, "A message of {Source} could not be confirmed. It comes again", context.Source);
        }
    }

    private static IncomingMessage Read(INatsJSMsg<byte[]> message)
    {
        var body = message.Data ?? Array.Empty<byte>();
        var headers = IncomingMessage.Visible((message.Headers ?? new NatsHeaders()).SelectMany(h => h.Value.Select(v => KeyValuePair.Create(h.Key, v ?? string.Empty))));
        var id = headers.GetValueOrDefault(IdHeader);

        // Ours win: only NATS knows these, and a rule can rely on them.
        headers["nats-subject"] = message.Subject;
        var attempt = 1L;
        if (message.Metadata is { } about)
        {
            var (number, time) = (about.Sequence.Stream.ToString(CultureInfo.InvariantCulture), about.Timestamp.ToUniversalTime());
            headers["nats-stream"] = about.Stream;
            headers["nats-sequence"] = number;
            headers["nats-time"] = time.ToString("O", CultureInfo.InvariantCulture);
            attempt = (long)about.NumDelivered;

            // With the time: a stream that was deleted and created again counts from 1, and those are other messages.
            id = string.IsNullOrWhiteSpace(id) ? $"{about.Stream}/{number}/{time.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)}" : id.Trim();
        }

        return new IncomingMessage(
            body.Length > IncomingMessage.MaxBytes ? IncomingMessage.Text(body) : IncomingMessage.Read(body), headers, new Dictionary<string, string>(), DateTimeOffset.UtcNow)
        {
            Id = id, Size = body.Length, Attempt = attempt,
        };
    }

    // One that somebody else has created is used as it is, as long as no message can get lost with it.
    private async Task<INatsJSConsumer> ConsumerAsync(NatsJSContext stream, ReceiverContext context, CancellationToken ct)
    {
        var (of, name, subject) = (context.Settings[Stream]!, ConsumerOf(context.Source, context.Settings), context.Settings[Subject]);
        INatsJSConsumer found;
        try
        {
            found = await stream.GetConsumerAsync(of, name, ct).ConfigureAwait(false);
        }
        catch (NatsJSApiException ex) when (ex.Error.ErrCode == ConsumerNotFound)
        {
            // Several servers can do this at once: the same settings are no conflict.
            return await stream.CreateOrUpdateConsumerAsync(
                of,
                new ConsumerConfig(name)
                {
                    Description = $"DotFlow, message source {context.Source}",
                    AckPolicy = ConsumerConfigAckPolicy.Explicit,
                    AckWait = this.AckWait,
                    MaxDeliver = -1,
                    FilterSubject = subject,
                    DeliverPolicy = context.Settings[StartWith] == OnlyNew ? ConsumerConfigDeliverPolicy.New : ConsumerConfigDeliverPolicy.All,
                },
                ct).ConfigureAwait(false);
        }

        var config = found.Info.Config;
        if (config.AckPolicy != ConsumerConfigAckPolicy.Explicit)
        {
            throw new MessagingException($"The consumer '{name}' doesn't ask for a confirmation of each message, so messages could be lost. Use another name.");
        }

        var now = config.FilterSubjects is { Count: > 0 } several ? several.ToList() : config.FilterSubject is { Length: > 0 } one ? new List<string> { one } : new List<string>();
        if (config.MaxDeliver <= 0 && (subject is null ? now.Count == 0 : now.Count == 1 && now[0] == subject))
        {
            return found;
        }

        return await stream.CreateOrUpdateConsumerAsync(of, config with { FilterSubject = subject, FilterSubjects = null, MaxDeliver = -1 }, ct).ConfigureAwait(false);
    }
}
