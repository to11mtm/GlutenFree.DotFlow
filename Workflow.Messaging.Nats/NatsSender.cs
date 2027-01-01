// <copyright file="NatsSender.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Messaging.Nats;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NATS.Client.Core;
using NATS.Client.JetStream;

/// <summary>Publishes questions to a JetStream stream.</summary>
/// <remarks>Each has a connection of its own: questions are rare, and a changed password counts at once.</remarks>
public sealed class NatsSender : IMessageSender, IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim few = new(8);

    /// <inheritdoc/>
    public string Way => NatsConnectionKind.Name;

    /// <inheritdoc/>
    public string ConnectionKind => NatsConnectionKind.Name;

    /// <inheritdoc/>
    public async Task SendAsync(KindSettings connection, OutgoingMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (NatsSourceKind.SubjectProblem(message.To, wildcards: false) is { } problem)
        {
            throw new MessagingException(problem);
        }

        await this.few.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Limit);
            await using var nats = await NatsLink.OpenAsync(connection, "DotFlow questions", limit.Token).ConfigureAwait(false);

            // A stream that got the id before says so, and that is as good.
            var taken = await new NatsJSContext(nats).PublishAsync(
                message.To, message.Body, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, new NatsJSPubOpts { MsgId = message.Id, RetryAttempts = 3 }, new NatsHeaders { ["Content-Type"] = "application/json" }, limit.Token).ConfigureAwait(false);
            if (taken.Error is not null)
            {
                throw new MessagingException($"NATS didn't take it: {taken.Error.Description}");
            }
        }
        catch (Exception ex) when (ex is NatsNoRespondersException or NatsJSPublishNoResponseException)
        {
            throw new MessagingException($"No JetStream stream takes the subject '{message.To}'.", ex);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw NatsLink.Explain(ex is OperationCanceledException ? new TimeoutException() : ex);
        }
        finally
        {
            this.few.Release();
        }
    }

    /// <inheritdoc/>
    public void Dispose() => this.few.Dispose();
}
