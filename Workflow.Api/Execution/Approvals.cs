// <copyright file="Approvals.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Execution;

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Workflow.Engine.Cluster;
using Workflow.Modules.Abstractions;
using Workflow.Persistence.Abstractions;

/// <summary>What an approval asks, for whoever may answer.</summary>
/// <param name="Question">The sentence.</param>
/// <param name="Values">What is to be judged; <c>null</c>: nothing but the sentence.</param>
public sealed record StoredQuestion(string Question, JsonElement? Values);

/// <summary>Opens approvals: stores what they ask, and makes the address for the answer.</summary>
public sealed class Approvals : IApprovals
{
    /// <summary>The most bytes a question can have with its values. All of them are listed together.</summary>
    public const int MaxQuestionBytes = 64 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IRunWaitStore waits;
    private readonly IWaitTypes types;
    private readonly ISignalAddresses addresses;
    private readonly SignalOptions signals;
    private readonly IExecutionCheckpointProtector protector;
    private readonly ILogger<Approvals> logger;

    /// <summary>Initializes a new instance of the <see cref="Approvals"/> class.</summary>
    /// <param name="waits">The waits.</param>
    /// <param name="types">Their types.</param>
    /// <param name="addresses">Makes addresses.</param>
    /// <param name="signals">Whether this server knows its own address.</param>
    /// <param name="protector">Encrypts questions.</param>
    /// <param name="logger">The logger.</param>
    public Approvals(
        IRunWaitStore waits, IWaitTypes types, ISignalAddresses addresses, SignalOptions signals, IExecutionCheckpointProtector protector, ILogger<Approvals> logger)
    {
        this.waits = waits;
        this.types = types;
        this.addresses = addresses;
        this.signals = signals;
        this.protector = protector;
        this.logger = logger;
    }

    /// <inheritdoc/>
    public async Task<string?> OpenAsync(Guid executionId, string nodeId, string type, ApprovalQuestion question, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(question);
        if (!(await this.types.FindAsync(new[] { type }, cancellationToken).ConfigureAwait(false)).TryGetValue(type, out var takesAddress))
        {
            throw new InvalidOperationException($"This server has no wait type '{type}', so nobody could answer.");
        }

        byte[] bytes;
        try
        {
            bytes = JsonSerializer.SerializeToUtf8Bytes(
                new StoredQuestion(question.Text, question.Values is null ? null : JsonSerializer.SerializeToElement(question.Values, Json)), Json);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or ArgumentException)
        {
            throw new InvalidOperationException($"The values of the approval can't be stored as JSON: {ex.Message}", ex);
        }

        if (bytes.Length > MaxQuestionBytes)
        {
            throw new InvalidOperationException($"The question has {bytes.Length} bytes with its values. It can have {MaxQuestionBytes}; send a link instead of the rest.");
        }

        if (!await this.waits.AnnounceAsync(executionId, nodeId, type, this.protector.Protect(bytes), cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The run has ended, so nobody can answer it.");
        }

        return takesAddress && this.signals.PublicUrl.Length > 0
            ? await this.addresses.CreateAsync(executionId, nodeId, null, cancellationToken).ConfigureAwait(false) // the type is stored already
            : null;
    }

    /// <summary>Reads a stored question.</summary>
    /// <param name="stored">The bytes; <c>null</c> for a plain wait.</param>
    /// <returns>The question; <c>null</c> when there is none, or it can't be read any more.</returns>
    public StoredQuestion? Read(byte[]? stored)
    {
        if (stored is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<StoredQuestion>(this.protector.Unprotect(stored), Json);
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "The question of an approval can't be read. Were the server's Data Protection keys replaced?");
            return null;
        }
    }
}
