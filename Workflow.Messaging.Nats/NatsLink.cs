// <copyright file="NatsLink.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Messaging.Nats;

using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NATS.Client.Core;
using NATS.Client.JetStream;

/// <summary>Opens connections, and says in words what is wrong.</summary>
internal static class NatsLink
{
    /// <summary>What is said where NATS has no JetStream.</summary>
    public const string NoJetStream = "This NATS server has no JetStream, or this user may not use it. Without it DotFlow doesn't take messages: one that is sent while no server listens would be lost.";

    private const int StreamNotFound = 10059;
    private const int NotEnabled = 10076;
    private const int NotEnabledForAccount = 10039;

    /// <summary>Connects.</summary>
    /// <param name="settings">The settings of the connection.</param>
    /// <param name="name">What the server's list of connections shows.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The connection. It is for the caller to close.</returns>
    /// <exception cref="MessagingException">It can't be opened.</exception>
    public static async Task<NatsConnection> OpenAsync(KindSettings settings, string name, CancellationToken ct)
    {
        var connection = new NatsConnection(NatsOpts.Default with
        {
            Url = settings[NatsConnectionKind.Url]!,
            Name = name,
            AuthOpts = AuthOf(settings),
            ConnectTimeout = TimeSpan.FromSeconds(10), // two are not enough where localhost is tried with IPv6 first, or far away
            HeaderEncoding = Encoding.UTF8, // a step's id can have any letters
        });
        try
        {
            await connection.ConnectAsync().AsTask().WaitAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch (Exception ex)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            throw Explain(ex);
        }
    }

    /// <summary>Says what an error means.</summary>
    /// <param name="ex">The error.</param>
    /// <param name="server">What the server has said about itself, if it was reached.</param>
    /// <returns>The same for people.</returns>
    public static MessagingException Explain(Exception ex, INatsServerInfo? server = null)
    {
        if (ex is MessagingException known)
        {
            return known;
        }

        for (var one = ex; one is not null; one = one.InnerException)
        {
            if (one is NatsServerException { IsAuthError: true })
            {
                return new MessagingException("NATS doesn't accept the sign-in.", ex);
            }
        }

        return ex switch
        {
            NatsNoRespondersException => new MessagingException(NoJetStream, ex),
            NatsNoReplyException or NatsJSApiNoResponseException when server is { JetStreamAvailable: false } => new MessagingException(NoJetStream, ex),
            NatsJSApiException { Error.ErrCode: NotEnabled or NotEnabledForAccount } => new MessagingException(NoJetStream, ex),
            NatsJSApiException { Error.ErrCode: StreamNotFound } => new MessagingException("NATS has no such stream. Whoever looks after NATS has to create it.", ex),
            NatsJSApiException api => new MessagingException($"NATS says: {api.Error.Description}", ex),
            NatsNoReplyException or NatsJSApiNoResponseException or TimeoutException => new MessagingException("NATS doesn't answer. Is this user allowed to do that?", ex),
            _ => new MessagingException($"NATS can't be reached, or the connection was lost: {ex.Message}", ex),
        };
    }

    private static NatsAuthOpts AuthOf(KindSettings settings) => settings[NatsConnectionKind.SignIn] switch
    {
        "user" => new NatsAuthOpts { Username = settings[NatsConnectionKind.User], Password = settings[NatsConnectionKind.Password] },
        "token" => new NatsAuthOpts { Token = settings[NatsConnectionKind.Token] },
        "credentials" => new NatsAuthOpts { Creds = settings[NatsConnectionKind.Credentials] },
        _ => NatsAuthOpts.Default,
    };
}
