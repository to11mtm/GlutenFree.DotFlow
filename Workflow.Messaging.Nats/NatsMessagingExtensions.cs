// <copyright file="NatsMessagingExtensions.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Messaging.Nats;

using Microsoft.Extensions.DependencyInjection;

/// <summary>Adds NATS to a server.</summary>
public static class NatsMessagingExtensions
{
    /// <summary>Messages can come from NATS, and approvals can ask there. Nothing connects until somebody defines a connection.</summary>
    /// <param name="services">The services.</param>
    /// <returns>The same <paramref name="services"/>.</returns>
    public static IServiceCollection AddNatsMessaging(this IServiceCollection services)
        => services
            .AddSingleton<IConnectionKind, NatsConnectionKind>()
            .AddSingleton<IMessageSourceKind, NatsSourceKind>()
            .AddSingleton<IMessageSender, NatsSender>();
}
