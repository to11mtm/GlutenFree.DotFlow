// <copyright file="ReceiverContext.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Messaging;

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

/// <summary>What a receiver works with.</summary>
/// <param name="Source">The source's name.</param>
/// <param name="Settings">The source's settings.</param>
/// <param name="Connection">The settings of its connection; <c>null</c> when its kind needs none.</param>
/// <param name="HandleAsync">
/// Deals with a message, and says what to do with it. Never throws. While a server stops, messages that were begun are still dealt with for a few seconds.
/// </param>
/// <param name="Listening">To be called once messages can come.</param>
/// <param name="Logger">The logger.</param>
public sealed record ReceiverContext(
    string Source, KindSettings Settings, KindSettings? Connection, Func<IncomingMessage, Task<MessageVerdict>> HandleAsync, Action Listening, ILogger Logger)
{
    private static readonly TimeSpan[] Pauses =
    {
        TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5),
    };

    /// <summary>Says how long to give a message back for.</summary>
    /// <param name="attempt">How often it was delivered, this time included.</param>
    /// <returns>The pause. It grows to five minutes.</returns>
    public static TimeSpan PauseBefore(long attempt) => Pauses[(int)Math.Clamp(attempt - 1, 0, Pauses.Length - 1)];
}
