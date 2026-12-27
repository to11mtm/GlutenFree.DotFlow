// <copyright file="CompletionOptions.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Execution;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>Who can be told that a run ended (section <c>Completion</c>).</summary>
public sealed class CompletionOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Completion";

    /// <summary>
    /// Gets the endpoints by name. A start request can only name one, never give an address: otherwise every caller
    /// could make this server call any address it reaches.
    /// </summary>
    public Dictionary<string, CompletionEndpoint> Endpoints { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Finds the configured spelling of a name.</summary>
    /// <param name="name">The name as a caller wrote it.</param>
    /// <returns>The name; <c>null</c> when there is no such endpoint.</returns>
    public string? Find(string name) => this.Endpoints.Keys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Throws when an endpoint can't work.</summary>
    public void ThrowIfInvalid()
    {
        foreach (var (name, endpoint) in this.Endpoints)
        {
            if (!Uri.TryCreate(endpoint.Url, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp))
            {
                throw new InvalidOperationException($"{SectionName}:Endpoints:{name}:Url must be an absolute http or https address.");
            }

            if (endpoint.Secret.Length < CompletionEndpoint.MinSecretLength)
            {
                throw new InvalidOperationException(
                    $"{SectionName}:Endpoints:{name}:Secret must have at least {CompletionEndpoint.MinSecretLength} characters. The receiver checks the signature with it.");
            }
        }
    }
}

/// <summary>A receiver of completion notices.</summary>
public sealed class CompletionEndpoint
{
    /// <summary>The shortest secret that is accepted.</summary>
    public const int MinSecretLength = 16;

    /// <summary>Gets or sets where notices are sent.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Gets or sets the secret that notices are signed with.</summary>
    public string Secret { get; set; } = string.Empty;
}
