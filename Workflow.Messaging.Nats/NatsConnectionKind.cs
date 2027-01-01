// <copyright file="NatsConnectionKind.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Messaging.Nats;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NATS.Client.Core;
using NATS.Client.JetStream;

/// <summary>A connection to NATS.</summary>
public sealed class NatsConnectionKind : IConnectionKind
{
    /// <summary>The kind.</summary>
    public const string Name = "nats";

    /// <summary>The servers.</summary>
    internal const string Url = "url";

    /// <summary>How to sign in.</summary>
    internal const string SignIn = "signIn";

    /// <summary>The user.</summary>
    internal const string User = "user";

    /// <summary>The user's password.</summary>
    internal const string Password = "password";

    /// <summary>A token.</summary>
    internal const string Token = "token";

    /// <summary>What is in a .creds file.</summary>
    internal const string Credentials = "credentials";

    private static readonly string[] Schemes = { "nats", "tls", "ws", "wss" };

    /// <inheritdoc/>
    public string Kind => Name;

    /// <inheritdoc/>
    public string Label => "NATS";

    /// <inheritdoc/>
    public string? Help => "It needs JetStream: without it, a message that is sent while no server listens would be lost.";

    /// <inheritdoc/>
    public IReadOnlyList<KindField> Fields { get; } = new KindField[]
    {
        new(Url, "Address")
        {
            Required = true, Destination = true, Example = "nats://nats.example.com:4222", Help = "Several servers of one cluster: with commas between them. tls:// encrypts the connection.",
        },
        new(SignIn, "Sign in with")
        {
            Choices = new FieldChoice[] { new("none", "Nothing"), new("user", "User and password"), new("token", "Token"), new("credentials", "Credentials file (.creds)") },
        },
        new(User, "User") { Required = true, If = new(SignIn, "user") },
        new(Password, "Password") { Required = true, Secret = true, If = new(SignIn, "user") },
        new(Token, "Token") { Required = true, Secret = true, If = new(SignIn, "token") },
        new(Credentials, "What is in the credentials file") { Required = true, Secret = true, Multiline = true, If = new(SignIn, "credentials") },
    };

    /// <inheritdoc/>
    public IReadOnlyList<string> ProblemsOf(KindSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var problems = new List<string>();
        foreach (var one in (settings[Url] ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Uri.TryCreate(one, UriKind.Absolute, out var address) || Array.IndexOf(Schemes, address.Scheme) < 0 || address.Host.Length == 0)
            {
                problems.Add("An address looks like nats://host:4222. It can also begin with tls://, ws:// or wss://.");
            }
            else if (address.UserInfo.Length > 0)
            {
                // The address is shown.
                problems.Add("The address can't have a user or password in it. They have fields of their own.");
            }
        }

        if (settings[Credentials] is { } credentials && !(credentials.Contains("USER JWT", StringComparison.Ordinal) && credentials.Contains("USER NKEY SEED", StringComparison.Ordinal)))
        {
            problems.Add("That isn't what is in a credentials file: it has a part 'NATS USER JWT' and a part 'USER NKEY SEED'.");
        }

        return problems;
    }

    /// <inheritdoc/>
    public async Task<string> TestAsync(KindSettings settings, CancellationToken ct)
    {
        try
        {
            await using var connection = await NatsLink.OpenAsync(settings, "DotFlow test", ct).ConfigureAwait(false);
            var server = connection.ServerInfo;
            var where = $"Connected to NATS {server?.Version} '{server?.Name}'.";
            try
            {
                await new NatsJSContext(connection).GetAccountInfoAsync(ct).ConfigureAwait(false);
                return where + " JetStream is on.";
            }
            catch (Exception ex) when (ex is NatsNoReplyException or NatsJSApiNoResponseException && server is { JetStreamAvailable: false })
            {
                throw NatsLink.Explain(ex, server);
            }
            catch (Exception ex) when (ex is NatsNoReplyException or NatsJSApiNoResponseException)
            {
                return where + " It has JetStream, but this user may not ask about it. That is fine if the user may use the streams.";
            }
        }
        catch (Exception ex) when (ex is not MessagingException && !ct.IsCancellationRequested)
        {
            throw NatsLink.Explain(ex);
        }
    }
}
