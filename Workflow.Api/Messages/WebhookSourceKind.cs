// <copyright file="WebhookSourceKind.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Messages;

using System;
using System.Collections.Generic;
using System.Linq;
using Workflow.Messaging;

/// <summary>Messages that other systems send over HTTP, signed.</summary>
public sealed class WebhookSourceKind : IMessageSourceKind
{
    /// <summary>How messages are signed.</summary>
    public const string Signature = "signature";

    /// <summary>What they are signed with.</summary>
    public const string Secret = "secret";

    /// <inheritdoc/>
    public string Kind => WebhookSignatures.Kind;

    /// <inheritdoc/>
    public string Label => "Webhook";

    /// <inheritdoc/>
    public string? Help => "Another system sends signed messages over HTTP to the address of the source.";

    /// <inheritdoc/>
    public IReadOnlyList<KindField> Fields { get; } = new KindField[]
    {
        new(Signature, "How a message proves who sent it")
        {
            Required = true,
            Choices = new FieldChoice[]
            {
                new("hmac-sha256", "Signed: HMAC-SHA256 of the body in X-Signature"), new("github", "GitHub"), new("stripe", "Stripe"),
                new(WebhookSignatures.Key, "The secret itself, as a bearer token (if it can't sign)"),
            },
        },
        new(Secret, "Secret") { Required = true, Secret = true, Help = $"At least {WebhookSignatures.ShortestSecret} characters." },
    };

    /// <inheritdoc/>
    public string? IdFrom(KindSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return WebhookSignatures.IdOf(settings[Signature] ?? string.Empty);
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> ProblemsOf(KindSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings[Secret]?.Length < WebhookSignatures.ShortestSecret
            ? new[] { $"The secret needs at least {WebhookSignatures.ShortestSecret} characters." }
            : Array.Empty<string>();
    }
}
