// <copyright file="SignalAddresses.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Execution;

using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Workflow.Modules.Abstractions;
using Workflow.Persistence.Abstractions;

/// <summary>How other systems reach this server to answer a wait (section <c>Signals</c>).</summary>
public sealed class SignalOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Signals";

    /// <summary>Gets or sets the address of this server as the other systems see it, such as <c>https://flow.example.com</c>.</summary>
    public string PublicUrl { get; set; } = string.Empty;

    /// <summary>Throws when the address can't work. None at all is allowed: then no workflow can make addresses.</summary>
    public void ThrowIfInvalid()
    {
        if (this.PublicUrl.Length == 0)
        {
            return;
        }

        if (!Uri.TryCreate(this.PublicUrl, UriKind.Absolute, out var url)
            || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp)
            || url.Query.Length > 0 || url.Fragment.Length > 0)
        {
            throw new InvalidOperationException($"{SectionName}:PublicUrl must be an absolute http or https address without a query.");
        }
    }
}

/// <summary>
/// The addresses of waits. The token in one is the run and the node, encrypted and signed with Data Protection: nothing has to be
/// stored for it, it can't be guessed, and it is good for one wait of one run. Every server with the same keys can read it.
/// </summary>
public sealed class SignalAddresses : ISignalAddresses
{
    /// <summary>The path of the endpoint; the token follows.</summary>
    public const string Path = "/api/v1/signals/";

    private const string Purpose = "DotFlow.SignalAddress.v1";
    private const int LongestToken = 4096;

    private readonly IDataProtector protector;
    private readonly SignalOptions options;
    private readonly IRunWaitStore waits;

    /// <summary>Initializes a new instance of the <see cref="SignalAddresses"/> class.</summary>
    /// <param name="provider">The Data Protection provider.</param>
    /// <param name="options">The options.</param>
    /// <param name="waits">Where the type of a wait is stored before its address is given to anybody.</param>
    public SignalAddresses(IDataProtectionProvider provider, SignalOptions options, IRunWaitStore waits)
    {
        ArgumentNullException.ThrowIfNull(provider);
        this.protector = provider.CreateProtector(Purpose);
        this.options = options;
        this.waits = waits ?? throw new ArgumentNullException(nameof(waits));
    }

    /// <inheritdoc/>
    public async Task<string> CreateAsync(Guid executionId, string waitNodeId, string? waitType, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(waitNodeId);
        if (this.options.PublicUrl.Length == 0)
        {
            throw new InvalidOperationException(
                $"This server doesn't know its own address. An administrator sets {SignalOptions.SectionName}:PublicUrl to the one that other systems reach it at.");
        }

        var plain = new byte[16 + Encoding.UTF8.GetByteCount(waitNodeId)];
        executionId.TryWriteBytes(plain);
        Encoding.UTF8.GetBytes(waitNodeId, plain.AsSpan(16));
        var token = ISignalAddresses.TokenPrefix + WebEncoders.Base64UrlEncode(this.protector.Protect(plain));
        if (token.Length > LongestToken)
        {
            throw new InvalidOperationException("The id of the waiting node is too long for an address.");
        }

        if (waitType is not null && !await this.waits.AnnounceAsync(executionId, waitNodeId, waitType, ct: cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The run has ended, so nobody can answer it.");
        }

        return this.options.PublicUrl.TrimEnd('/') + Path + token;
    }

    /// <summary>Reads a token.</summary>
    /// <param name="token">The token as it came.</param>
    /// <returns>The run and the waiting node; <c>null</c> when this server didn't make it, or its keys are gone.</returns>
    public (Guid ExecutionId, string NodeId)? Read(string token)
    {
        if (token.Length > LongestToken || !token.StartsWith(ISignalAddresses.TokenPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var plain = this.protector.Unprotect(WebEncoders.Base64UrlDecode(token[ISignalAddresses.TokenPrefix.Length..]));
            return (new Guid(plain.AsSpan(0, 16)), Encoding.UTF8.GetString(plain.AsSpan(16)));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }
}
