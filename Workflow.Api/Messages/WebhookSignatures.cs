// <copyright file="WebhookSignatures.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Messages;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Workflow.Api.Webhooks;
using Workflow.Core.Models;

/// <summary>How a webhook's messages prove who sent them.</summary>
public static class WebhookSignatures
{
    /// <summary>The kind of source.</summary>
    public const string Kind = "webhook";

    /// <summary>The secret itself, as <c>Authorization: Bearer …</c>. For senders that can't sign.</summary>
    public const string Key = "key";

    /// <summary>The shortest secret.</summary>
    public const int ShortestSecret = 16;

    private const string Bearer = "Bearer ";

    /// <summary>Checks a message.</summary>
    /// <param name="signature">How it is signed.</param>
    /// <param name="secret">The secret.</param>
    /// <param name="headers">The headers.</param>
    /// <param name="body">The body as it came.</param>
    /// <returns>What is wrong, for the log only; <c>null</c>: nothing.</returns>
    public static string? ProblemOf(string signature, string secret, IHeaderDictionary headers, byte[] body)
    {
        // Anybody can sign with an empty key.
        if (string.IsNullOrEmpty(secret))
        {
            return "the source has no secret";
        }

        if (signature == Key)
        {
            var sent = headers.Authorization.ToString();
            return sent.StartsWith(Bearer, StringComparison.OrdinalIgnoreCase)
                && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(sent[Bearer.Length..].Trim()), Encoding.UTF8.GetBytes(secret))
                ? null
                : "the key is missing or wrong";
        }

        if (WebhookSignatureValidatorRegistry.Resolve(signature) is not { } validator)
        {
            return $"there is no kind of signature '{signature}'";
        }

        var result = validator.Validate(headers, body, secret, WebhookRegistration.Create(Kind, Guid.Empty));
        return result.IsValid ? null : result.FailureReason ?? "the signature is wrong";
    }

    /// <summary>Gets where the sender's id of a message is, if the source doesn't say.</summary>
    /// <param name="signature">How its messages are signed.</param>
    /// <returns>An expression.</returns>
    public static string IdOf(string signature) => signature switch
    {
        "github" => "headers['x-github-delivery']",
        "stripe" => "body.id",
        _ => "headers['x-message-id']",
    };
}
