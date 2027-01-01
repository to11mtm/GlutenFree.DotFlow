// <copyright file="Kinds.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Messaging;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

/// <summary>Something that there are several kinds of. Each kind brings its settings and its checks.</summary>
public interface ISettingsKind
{
    /// <summary>Gets its name, such as <c>nats</c>.</summary>
    string Kind { get; }

    /// <summary>Gets what people see.</summary>
    string Label { get; }

    /// <summary>Gets what people should know about it.</summary>
    string? Help { get; }

    /// <summary>Gets the settings that it has.</summary>
    IReadOnlyList<KindField> Fields { get; }

    /// <summary>Says what is wrong with settings. What the fields say themselves (required, choices) has been checked already.</summary>
    /// <param name="settings">The settings.</param>
    /// <returns>One sentence for each problem.</returns>
    IReadOnlyList<string> ProblemsOf(KindSettings settings);
}

/// <summary>A kind of connection: how to reach a broker, with its credentials.</summary>
public interface IConnectionKind : ISettingsKind
{
    /// <summary>Tries a connection.</summary>
    /// <param name="settings">Its settings.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What was found, for people.</returns>
    /// <exception cref="MessagingException">It doesn't work; the message says why.</exception>
    Task<string> TestAsync(KindSettings settings, CancellationToken ct);
}

/// <summary>A kind of message source.</summary>
public interface IMessageSourceKind : ISettingsKind
{
    /// <summary>Gets where the sender's id of a message is, if the source doesn't say.</summary>
    /// <param name="settings">The source's settings.</param>
    /// <returns>An expression; <c>null</c>: the message brings its id itself (<see cref="IncomingMessage.Id"/>).</returns>
    string? IdFrom(KindSettings settings);
}

/// <summary>
/// A kind of source that DotFlow gets its messages from itself. The host runs one receiver for each source, on every server, and starts it again when
/// it ends, when a setting changes, or when the connection was lost.
/// </summary>
public interface IReceivedSourceKind : IMessageSourceKind
{
    /// <summary>Gets the kind of connection that its sources name in <see cref="MessageFields.Connection"/>; <c>null</c>: they need none.</summary>
    string? ConnectionKind { get; }

    /// <summary>
    /// Gets what servers share the work by, such as a consumer or a queue. Two sources with the same one would take each other's messages, so
    /// that isn't allowed.
    /// </summary>
    /// <param name="source">The source's name.</param>
    /// <param name="settings">Its settings.</param>
    /// <returns>The place, unique for a connection.</returns>
    string PlaceOf(string source, KindSettings settings);

    /// <summary>
    /// Takes messages until it is cancelled, hands each to <see cref="ReceiverContext.HandleAsync"/>, and does with it what the verdict says:
    /// <see cref="MessageVerdict.Done"/> and <see cref="MessageVerdict.SetAside"/> confirm it, <see cref="MessageVerdict.Later"/> gives it back, for
    /// about <see cref="ReceiverContext.PauseBefore"/>. It makes no difference whether the broker tells it about messages, or it has to ask.
    /// </summary>
    /// <param name="context">The source and its connection.</param>
    /// <param name="ct">Cancelled when it has to stop.</param>
    /// <returns>A task that ends when it has stopped.</returns>
    /// <exception cref="MessagingException">It can't go on; the message says why. The host tries again after a while.</exception>
    Task ReceiveAsync(ReceiverContext context, CancellationToken ct);
}

/// <summary>A way to send a question through a connection.</summary>
public interface IMessageSender
{
    /// <summary>Gets its name, as in the <c>askBy</c> of an approval.</summary>
    string Way { get; }

    /// <summary>Gets the kind of connection that it needs.</summary>
    string ConnectionKind { get; }

    /// <summary>Sends a message, and waits until the broker has it for good.</summary>
    /// <param name="connection">The settings of the connection.</param>
    /// <param name="message">The message.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that ends when the broker has it.</returns>
    /// <exception cref="MessagingException">It wasn't taken; the message says why.</exception>
    Task SendAsync(KindSettings connection, OutgoingMessage message, CancellationToken ct);
}

/// <summary>A message to send.</summary>
/// <param name="To">Where to, such as a subject or a queue.</param>
/// <param name="Id">Its id. The broker can use it to notice that a message came twice.</param>
/// <param name="Body">JSON in UTF-8.</param>
public sealed record OutgoingMessage(string To, string Id, ReadOnlyMemory<byte> Body);

/// <summary>The names of settings that the host itself knows.</summary>
public static class MessageFields
{
    /// <summary>The connection that a source uses.</summary>
    public const string Connection = "connection";

    /// <summary>Where the sender's id of a message is, as an expression. Every source can have it.</summary>
    public const string IdFrom = "idFrom";
}

/// <summary>A broker can't be used. The message is for people, and has no secrets.</summary>
public sealed class MessagingException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="MessagingException"/> class.</summary>
    public MessagingException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="MessagingException"/> class.</summary>
    /// <param name="message">What is wrong.</param>
    public MessagingException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="MessagingException"/> class.</summary>
    /// <param name="message">What is wrong.</param>
    /// <param name="inner">Why.</param>
    public MessagingException(string message, Exception? inner)
        : base(message, inner)
    {
    }
}
