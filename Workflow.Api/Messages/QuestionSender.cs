// <copyright file="QuestionSender.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Messages;

using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Workflow.Messaging;
using Workflow.Modules.Abstractions;
using Workflow.Persistence.Abstractions;

/// <summary>Sends questions of approvals through connections. Workflows name a connection and never see what is in it.</summary>
public sealed class QuestionSender : IQuestionSender
{
    private readonly IMessageConnectionStore store;
    private readonly MessageConnectionService connections;
    private readonly MessageKinds kinds;
    private readonly ILogger<QuestionSender> logger;

    /// <summary>Initializes a new instance of the <see cref="QuestionSender"/> class.</summary>
    /// <param name="store">The connections.</param>
    /// <param name="connections">Reads connections.</param>
    /// <param name="kinds">The ways to ask.</param>
    /// <param name="logger">The logger.</param>
    public QuestionSender(IMessageConnectionStore store, MessageConnectionService connections, MessageKinds kinds, ILogger<QuestionSender> logger)
    {
        this.store = store;
        this.connections = connections;
        this.kinds = kinds;
        this.logger = logger;
    }

    /// <inheritdoc/>
    public async Task<string?> ProblemOfAsync(string way, string connection, CancellationToken cancellationToken = default)
        => (await this.FindAsync(way, connection, cancellationToken).ConfigureAwait(false)).Problem;

    /// <inheritdoc/>
    public async Task<string?> SendAsync(QuestionToSend question, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(question);
        try
        {
            var (sender, connection, problem) = await this.FindAsync(question.Way, question.Connection, cancellationToken).ConfigureAwait(false);
            if (problem is not null)
            {
                return problem;
            }

            if (this.connections.SettingsOf(connection!) is not { } settings)
            {
                return $"The connection '{question.Connection}' can't be read any more. An administrator has to enter it again.";
            }

            await sender!.SendAsync(settings, new OutgoingMessage(question.To, question.Id, JsonSerializer.SerializeToUtf8Bytes(question.Body)), cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (MessagingException ex)
        {
            this.logger.LogDebug(ex, "The question {Id} could not be sent through {Connection}", question.Id, question.Connection);
            return ex.Message;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            this.logger.LogError(ex, "The question {Id} could not be sent through {Connection}", question.Id, question.Connection);
            return $"An unexpected error with the connection '{question.Connection}'. The server's log has more.";
        }
    }

    private async Task<(IMessageSender? Sender, MessageConnection? Connection, string? Problem)> FindAsync(string way, string name, CancellationToken ct)
    {
        if (this.kinds.Senders.FirstOrDefault(s => s.Way == way) is not { } sender)
        {
            return (null, null, $"This server can't ask by {way}.");
        }

        var connection = await this.store.GetAsync(name, ct).ConfigureAwait(false);
        return connection is null ? (null, null, $"This server has no message connection '{name}'.")
            : connection.Kind != sender.ConnectionKind ? (null, null, $"The message connection '{name}' is of the kind {connection.Kind}, not {sender.ConnectionKind}.")
            : (sender, connection, null);
    }
}
