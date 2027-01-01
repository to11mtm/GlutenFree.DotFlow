// <copyright file="MessageSourceOptions.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Messages;

using System;
using System.Collections.Generic;
using System.Linq;
using Workflow.Core.Models;

/// <summary>The message sources that the server's settings define (section <c>Messages:Sources</c>, by name). The UI can't change them.</summary>
public sealed class MessageSourceOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Messages";

    /// <summary>Gets or sets the sources.</summary>
    public Dictionary<string, MessageSourceRules> Sources { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Throws when a source can't work.</summary>
    public void ThrowIfInvalid()
    {
        foreach (var (id, rules) in this.Sources)
        {
            if (MessageSourceRules.ProblemsOf(id, rules, secretIsKnown: false) is { Count: > 0 } problems)
            {
                throw new InvalidOperationException($"{SectionName}:Sources:{id}: {string.Join(" ", problems)}");
            }
        }
    }
}

/// <summary>A source, in the server's settings and in the API.</summary>
public sealed class MessageSourceRules
{
    /// <summary>The longest expression.</summary>
    public const int MaxExpression = 1000;

    private const int MostWorkflows = 200;

    /// <summary>Gets or sets what it is. There is only <c>webhook</c> so far.</summary>
    public string Kind { get; set; } = WebhookSignatures.Kind;

    /// <summary>Gets or sets how a message proves who sent it, one of <see cref="WebhookSignatures.All"/>.</summary>
    public string? Signature { get; set; }

    /// <summary>Gets or sets the secret that the sender signs with.</summary>
    public string? Secret { get; set; }

    /// <summary>Gets or sets where the sender's id of a message is, as an expression. Without one: where the kind of signature has it.</summary>
    public string? IdFrom { get; set; }

    /// <summary>Gets or sets a value indicating whether its messages are taken.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets the workflows that it may start; none: all.</summary>
    public List<Guid>? Workflows { get; set; }

    /// <summary>Says what is wrong with a source.</summary>
    /// <param name="id">Its name.</param>
    /// <param name="rules">The source.</param>
    /// <param name="secretIsKnown">Whether there is a secret from before.</param>
    /// <returns>One sentence for each problem.</returns>
    public static IReadOnlyList<string> ProblemsOf(string id, MessageSourceRules? rules, bool secretIsKnown)
    {
        var problems = new List<string>();
        if (!WaitTypeId.IsValid(id))
        {
            problems.Add($"The name needs {WaitTypeId.Rule}.");
        }

        if (rules is null)
        {
            problems.Add("It has no settings.");
            return problems;
        }

        if (rules.Kind != WebhookSignatures.Kind)
        {
            problems.Add($"'{rules.Kind}' is not a kind of source. There is: {WebhookSignatures.Kind}.");
        }

        if (!WebhookSignatures.All.Contains(rules.Signature, StringComparer.Ordinal))
        {
            problems.Add($"Choose how messages are signed: {string.Join(", ", WebhookSignatures.All)}. Without that, anybody could send them.");
        }

        if (string.IsNullOrWhiteSpace(rules.Secret) ? !secretIsKnown : rules.Secret.Length < WebhookSignatures.ShortestSecret)
        {
            problems.Add($"The secret needs at least {WebhookSignatures.ShortestSecret} characters.");
        }

        if (rules.IdFrom is { Length: > MaxExpression })
        {
            problems.Add($"An expression can have {MaxExpression} characters.");
        }

        if (rules.Workflows is { Count: > MostWorkflows })
        {
            problems.Add($"A source can name {MostWorkflows} workflows.");
        }

        return problems;
    }
}
