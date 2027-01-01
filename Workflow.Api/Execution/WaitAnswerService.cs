// <copyright file="WaitAnswerService.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Execution;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Microsoft.Extensions.Logging;
using Workflow.Api.Webhooks;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Persistence.Abstractions;

/// <summary>What became of an answer.</summary>
public enum AnswerStatus
{
    /// <summary>Stored; the run goes on.</summary>
    Stored,

    /// <summary>There already is an answer, which stays.</summary>
    AlreadyAnswered,

    /// <summary>The deadline was faster.</summary>
    TimedOut,

    /// <summary>There is no such run, or it has ended.</summary>
    RunOver,

    /// <summary>The run doesn't wait there.</summary>
    NoWait,

    /// <summary>Another run took the approval's place.</summary>
    Replaced,

    /// <summary>The wait's type doesn't allow it. The wait stays open.</summary>
    NotAllowed,

    /// <summary>No run could use it.</summary>
    Unusable,

    /// <summary>It is too large.</summary>
    TooLarge,

    /// <summary>The database can't be reached. Sending it again later helps.</summary>
    StoreDown,
}

/// <summary>What became of an answer, and why.</summary>
/// <param name="Status">What became of it.</param>
/// <param name="Reason">Why it wasn't stored, for whoever sent it.</param>
public sealed record AnswerResult(AnswerStatus Status, string? Reason = null);

/// <summary>
/// The one way in for answers to waiting runs, however they come (docs/architecture/plans/15-answer-triggers.md). It checks and encrypts the
/// answer, stores it, and wakes the run. Whether it is allowed is decided by the store.
/// </summary>
public sealed class WaitAnswerService
{
    /// <summary>The largest answer, in bytes.</summary>
    public const int MaxAnswerBytes = 1024 * 1024;

    /// <summary>How many levels an answer can have. It is stored inside other JSON, which has a limit of 64.</summary>
    public const int MaxDepth = 32;

    private static readonly byte[] NoAnswer = "null"u8.ToArray();

    private readonly IRunWaitStore waits;
    private readonly IWaitTypeStore types;
    private readonly IExecutionCheckpointProtector protector;
    private readonly WorkflowSupervisorActorRef supervisor;
    private readonly ILogger<WaitAnswerService> logger;

    /// <summary>Initializes a new instance of the <see cref="WaitAnswerService"/> class.</summary>
    /// <param name="waits">The waits.</param>
    /// <param name="types">Their types.</param>
    /// <param name="protector">Encrypts answers.</param>
    /// <param name="supervisor">Is told about answers.</param>
    /// <param name="logger">The logger.</param>
    public WaitAnswerService(
        IRunWaitStore waits,
        IWaitTypeStore types,
        IExecutionCheckpointProtector protector,
        WorkflowSupervisorActorRef supervisor,
        ILogger<WaitAnswerService> logger)
    {
        this.waits = waits;
        this.types = types;
        this.protector = protector;
        this.supervisor = supervisor;
        this.logger = logger;
    }

    /// <summary>Reads a request's body up to a limit.</summary>
    /// <param name="body">The body.</param>
    /// <param name="limit">The most bytes.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The bytes without a byte order mark; <c>null</c>: too many.</returns>
    public static async Task<ReadOnlyMemory<byte>?> ReadAsync(Stream body, int limit, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        ReadOnlyMemory<byte> bytes = buffer.ToArray();
        return bytes.Span.StartsWith("\uFEFF"u8) ? bytes[3..] : bytes;
    }

    /// <summary>Says why somebody can't answer a wait.</summary>
    /// <param name="refusal">Why not.</param>
    /// <param name="type">The wait's type.</param>
    /// <param name="way">How the answer comes.</param>
    /// <returns>A sentence. It doesn't say who may.</returns>
    public static string Explain(WaitRefusal refusal, string? type, string way) => refusal switch
    {
        WaitRefusal.UnknownType => $"This server has no wait type '{type}' any more, so nobody can answer. An administrator can add it again.",
        WaitRefusal.WayIsOff when way == WaitWays.Address => $"Waits of the type '{type}' can't be answered at an address.",
        WaitRefusal.WayIsOff when way.StartsWith(WaitWays.SourcePrefix, StringComparison.Ordinal) => $"Waits of the type '{type}' can't be answered by messages of '{way[WaitWays.SourcePrefix.Length..]}'.",
        WaitRefusal.WayIsOff => $"Waits of the type '{type}' can't be answered through the API.",
        WaitRefusal.SignInIsOff => $"The wait type '{type}' names who may answer, but nobody signs in to this server (Api:Auth:Require is off), so it can't tell who you are.",
        _ when type is null => $"Only a caller with the role {WaitRule.ResponderRole} or Admin may answer.",
        _ => $"The wait type '{type}' doesn't allow you to answer.",
    };

    /// <summary>Takes an answer.</summary>
    /// <param name="executionId">The run.</param>
    /// <param name="nodeId">The waiting node.</param>
    /// <param name="answer">The answer as JSON in UTF-8. Nothing at all is an answer without content.</param>
    /// <param name="by">Who answers, and in which way.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What became of it.</returns>
    public async Task<AnswerResult> AnswerAsync(Guid executionId, string nodeId, ReadOnlyMemory<byte> answer, Answerer by, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(by);
        if (answer.Length > MaxAnswerBytes)
        {
            return TooLarge();
        }

        if (answer.Span.Trim(" \t\r\n"u8).Length == 0)
        {
            answer = NoAnswer;
        }

        bool? decision = null;
        try
        {
            using var json = JsonDocument.Parse(answer, new JsonDocumentOptions { MaxDepth = MaxDepth });
            decision = ApprovalAnswer.Read(json.RootElement);
            if (ProblemOf(json.RootElement) is { } problem)
            {
                return new AnswerResult(AnswerStatus.Unusable, $"The answer can't be used: {problem}.");
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return new AnswerResult(AnswerStatus.Unusable, $"The answer must be JSON in UTF-8, with at most {MaxDepth} levels.");
        }

        SignalResult result;
        string? refusal = null;
        try
        {
            // An approval stays open until somebody says yes or no. What it asks was stored before anybody could answer.
            if (decision is null && await this.waits.GetQuestionAsync(executionId, nodeId, ct).ConfigureAwait(false) is not null)
            {
                return await this.RefusalAsync(executionId, nodeId, by, ct).ConfigureAwait(false) is { } why
                    ? new AnswerResult(AnswerStatus.NotAllowed, why)
                    : new AnswerResult(AnswerStatus.Unusable, $"This is an approval. The answer needs {ApprovalAnswer.Rule}.");
            }

            result = await this.waits.SignalAsync(executionId, nodeId, this.protector.Protect(answer.ToArray()), by, DateTimeOffset.UtcNow, decision, ct).ConfigureAwait(false);
            if (result == SignalResult.NotAllowed)
            {
                refusal = await this.RefusalAsync(executionId, nodeId, by, ct).ConfigureAwait(false) ?? Explain(WaitRefusal.NotNamed, null, by.Way);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            this.logger.LogError(ex, "The answer to node {NodeId} of run {ExecutionId} could not be stored", nodeId, executionId);
            return new AnswerResult(AnswerStatus.StoreDown, "The answer could not be stored. Send it again later.");
        }

        switch (result)
        {
            case SignalResult.Stored or SignalResult.StoredForParked:
                // Only to be quick: whoever has the run, or the next scan, finds the answer in the store.
                this.supervisor.ActorRef.Tell(new WaitAnswered(executionId, nodeId), ActorRefs.NoSender);
                return new AnswerResult(AnswerStatus.Stored);

            case SignalResult.AlreadyAnswered:
                return new AnswerResult(AnswerStatus.AlreadyAnswered);

            case SignalResult.TimedOut:
                return new AnswerResult(AnswerStatus.TimedOut, "The deadline has passed.");

            case SignalResult.Replaced:
                return new AnswerResult(AnswerStatus.Replaced, "Another run asked about the same, and its approval counts instead of this one.");

            case SignalResult.NoWait:
                return new AnswerResult(AnswerStatus.NoWait, "The run doesn't wait there.");

            case SignalResult.NotAllowed:
                this.logger.LogInformation(
                    "An answer to node {NodeId} of run {ExecutionId} was refused ({Way}, {Caller}): {Reason}", nodeId, executionId, by.Way, by.Caller, refusal);
                return new AnswerResult(AnswerStatus.NotAllowed, refusal);

            default:
                return new AnswerResult(AnswerStatus.RunOver, "The run is over.");
        }
    }

    /// <summary>Finds the approval or wait that a reference is for: an approval's own, or the one that DotFlow gives each.</summary>
    /// <param name="type">Its type.</param>
    /// <param name="reference">The reference.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The approval; <c>null</c> when none of this type has the reference.</returns>
    public async Task<ApprovalHolder?> FindAsync(string type, string reference, CancellationToken ct = default)
    {
        if (await this.waits.FindApprovalAsync(type, reference, ct).ConfigureAwait(false) is { } own)
        {
            return own;
        }

        // The run and the node, as the approval step writes it.
        var slash = reference.IndexOf('/', StringComparison.Ordinal);
        return slash > 0
            && Guid.TryParse(reference.AsSpan(0, slash), out var run)
            && string.Equals(await this.waits.GetTypeAsync(run, reference[(slash + 1)..], ct).ConfigureAwait(false), type, StringComparison.Ordinal)
            ? new ApprovalHolder(run, reference[(slash + 1)..])
            : null;
    }

    /// <summary>Makes the result for a body that is too large.</summary>
    /// <returns>The result.</returns>
    internal static AnswerResult TooLarge() => new(AnswerStatus.TooLarge, $"An answer can have {MaxAnswerBytes} bytes.");

    /// <summary>Says why an answer can't be used by a run.</summary>
    /// <param name="answer">The answer.</param>
    /// <returns>The reason; <c>null</c> when it is fine.</returns>
    internal static string? ProblemOf(JsonElement answer)
    {
        switch (answer.ValueKind)
        {
            case JsonValueKind.String:
                return ProblemOf(answer.GetString()!);

            case JsonValueKind.Number:
                return answer.TryGetDouble(out var number) && double.IsFinite(number) ? null : "a number is too large";

            case JsonValueKind.Array:
                foreach (var item in answer.EnumerateArray())
                {
                    if (ProblemOf(item) is { } problem)
                    {
                        return problem;
                    }
                }

                return null;

            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in answer.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                    {
                        return "an object has the same name twice";
                    }

                    if ((ProblemOf(property.Name) ?? ProblemOf(property.Value)) is { } problem)
                    {
                        return problem;
                    }
                }

                return null;

            default:
                return null;
        }
    }

    // Postgres can't keep it.
    private static string? ProblemOf(string text) => text.Contains('\0') ? "a text contains the character U+0000" : null;

    // Only for the message. The store has decided, and what it decided on may have changed since.
    private async Task<string?> RefusalAsync(Guid executionId, string nodeId, Answerer by, CancellationToken ct)
    {
        var typeId = await this.waits.GetTypeAsync(executionId, nodeId, ct).ConfigureAwait(false);
        var type = typeId is null ? null : await this.types.GetAsync(typeId, ct).ConfigureAwait(false);
        return WaitRule.Check(typeId, type, by) is { } refusal ? Explain(refusal, typeId, by.Way) : null;
    }
}
