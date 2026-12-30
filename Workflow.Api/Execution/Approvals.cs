// <copyright file="Approvals.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Execution;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Microsoft.Extensions.Logging;
using Workflow.Api.Webhooks;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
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
    private readonly IWaitTypeStore types;
    private readonly ISignalAddresses addresses;
    private readonly SignalOptions signals;
    private readonly IExecutionCheckpointProtector protector;
    private readonly WorkflowSupervisorActorRef supervisor;
    private readonly ILogger<Approvals> logger;

    /// <summary>Initializes a new instance of the <see cref="Approvals"/> class.</summary>
    /// <param name="waits">The waits.</param>
    /// <param name="types">Their types.</param>
    /// <param name="addresses">Makes addresses.</param>
    /// <param name="signals">Whether this server knows its own address.</param>
    /// <param name="protector">Encrypts questions.</param>
    /// <param name="supervisor">Is told about replaced approvals.</param>
    /// <param name="logger">The logger.</param>
    public Approvals(
        IRunWaitStore waits, IWaitTypeStore types, ISignalAddresses addresses, SignalOptions signals, IExecutionCheckpointProtector protector,
        WorkflowSupervisorActorRef supervisor, ILogger<Approvals> logger)
    {
        this.waits = waits;
        this.types = types;
        this.addresses = addresses;
        this.signals = signals;
        this.protector = protector;
        this.supervisor = supervisor;
        this.logger = logger;
    }

    /// <inheritdoc/>
    public async Task<string?> OpenAsync(Guid executionId, string nodeId, string type, ApprovalQuestion question, string? reference = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(question);
        if (await this.types.GetAsync(type, cancellationToken).ConfigureAwait(false) is not { } rules)
        {
            throw new InvalidOperationException($"This server has no wait type '{type}', so nobody could answer.");
        }

        var stored = new StoredQuestion(question.Text, null);
        byte[] bytes;
        try
        {
            stored = stored with { Values = question.Values is null ? null : JsonSerializer.SerializeToElement(question.Values, Json) };
            bytes = JsonSerializer.SerializeToUtf8Bytes(stored, Json);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or ArgumentException)
        {
            throw new InvalidOperationException($"The values of the approval can't be stored as JSON: {ex.Message}", ex);
        }

        if (bytes.Length > MaxQuestionBytes)
        {
            throw new InvalidOperationException($"The question has {bytes.Length} bytes with its values. It can have {MaxQuestionBytes}; send a link instead of the rest.");
        }

        var approval = new NewApproval(type, this.protector.Protect(bytes), reference);
        for (var attempt = 0; ; attempt++)
        {
            var claim = await this.waits.OpenApprovalAsync(executionId, nodeId, approval, cancellationToken).ConfigureAwait(false);
            if (claim.Stored)
            {
                break;
            }

            if (claim.Holder is not { } holder)
            {
                throw new InvalidOperationException("The run has ended, so nobody can answer it.");
            }

            if (holder.ExecutionId == executionId)
            {
                throw new InvalidOperationException($"The approval '{holder.NodeId}' of this run has the reference '{reference}' already. Use another type or reference for one of them.");
            }

            // Runs that keep replacing each other: one of them has to stop.
            if (!rules.Replaces || attempt == 10)
            {
                throw new InvalidOperationException(await this.TakenAsync(holder, type, reference!, stored, cancellationToken).ConfigureAwait(false));
            }

            if (await this.waits.ReplaceApprovalAsync(holder, type, reference!, executionId, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false))
            {
                this.logger.LogWarning(
                    "The approval {NodeId} of run {ExecutionId} was replaced: run {NewExecutionId} asks about the same reference", holder.NodeId, holder.ExecutionId, executionId);

                // Only to be quick, as for an answer.
                this.supervisor.ActorRef.Tell(new WaitAnswered(holder.ExecutionId, holder.NodeId), ActorRefs.NoSender);
            }
        }

        return rules.Ways.Contains(WaitWays.Address, StringComparer.Ordinal) && this.signals.PublicUrl.Length > 0
            ? await this.addresses.CreateAsync(executionId, nodeId, null, cancellationToken).ConfigureAwait(false) // the type is stored already
            : null;
    }

    /// <inheritdoc/>
    public Task RemindAsync(Guid executionId, string nodeId, DateTimeOffset at, IReadOnlyDictionary<string, object?> request, CancellationToken cancellationToken = default)
        => this.waits.SetReminderAsync(executionId, nodeId, at, this.protector.Protect(JsonSerializer.SerializeToUtf8Bytes(request, Json)), cancellationToken);

    /// <summary>Reads what a reminder sends.</summary>
    /// <param name="stored">The bytes.</param>
    /// <returns>The settings of the HTTP request.</returns>
    public JsonElement ReadReminder(byte[] stored) => JsonSerializer.Deserialize<JsonElement>(this.protector.Unprotect(stored), Json);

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

    // What is different: a changed order is another case than a wrong number.
    private static IReadOnlyList<string> Changes(JsonElement? before, JsonElement? now)
    {
        if (before is not { ValueKind: JsonValueKind.Object } old || now is not { ValueKind: JsonValueKind.Object } next)
        {
            return JsonElement.DeepEquals(before ?? default, now ?? default) ? Array.Empty<string>() : new[] { "the values" };
        }

        var names = old.EnumerateObject().Concat(next.EnumerateObject()).Select(p => p.Name).Distinct(StringComparer.Ordinal);
        return names.Where(n => !(old.TryGetProperty(n, out var a) && next.TryGetProperty(n, out var b) && JsonElement.DeepEquals(a, b))).ToList();
    }

    // Only the names of what changed: whoever sees this run may not be allowed to see what the other one asks.
    private async Task<string> TakenAsync(ApprovalHolder holder, string type, string reference, StoredQuestion asks, CancellationToken ct)
    {
        var other = this.Read(await this.waits.GetQuestionAsync(holder.ExecutionId, holder.NodeId, ct).ConfigureAwait(false));
        var changed = other is null ? Array.Empty<string>() : Changes(other.Values, asks.Values);
        return $"Run {holder.ExecutionId} already has an approval of the type '{type}' for '{reference}', and keeps the reference until it ends. "
            + (changed.Count == 0 ? "It asks about the same values. " : $"Different there: {string.Join(", ", changed.Take(10))}. ")
            + "If the newer one should count, an administrator can let the type replace older approvals.";
    }
}
