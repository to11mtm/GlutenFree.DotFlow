// <copyright file="ExecutionCheckpointSerializer.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

using System.Buffers.Binary;
using System.Globalization;
using MessagePack;
using Workflow.Core.Models;
using Workflow.Engine.Messages;
using Workflow.Engine.Models;

namespace Workflow.Engine.Serialization;

/// <summary>
/// An <see cref="ExecutionCheckpoint"/> as it is stored: definition as the project's workflow JSON, every
/// <c>object?</c> value as a <see cref="WireValue"/> tree. Node outputs are parallel arrays by node.
/// </summary>
/// <param name="ExecutionId">The execution id.</param>
/// <param name="Sequence">The checkpoint sequence.</param>
/// <param name="Definition">The definition as UTF-8 JSON.</param>
/// <param name="InputKeys">The input names.</param>
/// <param name="InputValues">The input values, parallel to <paramref name="InputKeys"/>.</param>
/// <param name="StartOptions">The start options, if any.</param>
/// <param name="StartedAt">The start time, ISO 8601 round-trip text.</param>
/// <param name="VariableKeys">The variable names.</param>
/// <param name="VariableValues">The variable values, parallel to <paramref name="VariableKeys"/>.</param>
/// <param name="CompletedNodes">The completed node ids.</param>
/// <param name="FailedNodes">The failed node ids.</param>
/// <param name="SkippedNodes">The skipped node ids.</param>
/// <param name="OutputNodes">The ids of the nodes that have outputs.</param>
/// <param name="OutputKeys">Per node in <paramref name="OutputNodes"/>, its output names.</param>
/// <param name="OutputValues">Per node in <paramref name="OutputNodes"/>, its output values.</param>
/// <param name="InactiveEdges">The inactive connection indexes.</param>
/// <param name="ActivatedNodes">The nodes a finished predecessor already fired an edge into.</param>
/// <param name="RetryNodes">The nodes with retry attempts.</param>
/// <param name="RetryCounts">The attempts, parallel to <paramref name="RetryNodes"/>.</param>
/// <param name="StartedNodes">The nodes cleared to start but not settled.</param>
/// <param name="NotResumableReason">Why the checkpoint can't be resumed, if so.</param>
/// <param name="ResumesWithoutProgress">How many resumes in a row completed no node.</param>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record ExecutionCheckpointWire(
    Guid ExecutionId,
    long Sequence,
    byte[] Definition,
    string[] InputKeys,
    WireValue[] InputValues,
    ExecutionStartOptions? StartOptions,
    string StartedAt,
    string[] VariableKeys,
    WireValue[] VariableValues,
    string[] CompletedNodes,
    string[] FailedNodes,
    string[] SkippedNodes,
    string[] OutputNodes,
    string[][] OutputKeys,
    WireValue[][] OutputValues,
    int[] InactiveEdges,
    string[] ActivatedNodes,
    string[] RetryNodes,
    int[] RetryCounts,
    string[] StartedNodes,
    string? NotResumableReason,
    int ResumesWithoutProgress = 0);

/// <summary>Format 2: a checkpoint of a run with waiting nodes.</summary>
/// <param name="Checkpoint">Everything that format 1 holds.</param>
/// <param name="WaitNodes">The waiting nodes.</param>
/// <param name="WaitDeadlines">Their deadlines, ISO 8601 round-trip text or null, parallel to <paramref name="WaitNodes"/>.</param>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record ExecutionCheckpointWire2(
    ExecutionCheckpointWire Checkpoint,
    string[] WaitNodes,
    string?[] WaitDeadlines);

/// <summary>
/// Thrown when checkpoint bytes can't be read: an unknown format version, or corrupt or truncated data.
/// </summary>
public sealed class ExecutionCheckpointFormatException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="ExecutionCheckpointFormatException"/> class.</summary>
    /// <param name="message">What is wrong with the bytes.</param>
    /// <param name="foundVersion">The version the bytes declare, if it could be read.</param>
    /// <param name="inner">The underlying failure, if any.</param>
    public ExecutionCheckpointFormatException(string message, int? foundVersion = null, Exception? inner = null)
        : base(message, inner)
    {
        this.FoundVersion = foundVersion;
    }

    /// <summary>Initializes a new instance of the <see cref="ExecutionCheckpointFormatException"/> class.</summary>
    public ExecutionCheckpointFormatException()
        : this("The checkpoint can't be read.", null, null)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ExecutionCheckpointFormatException"/> class.</summary>
    /// <param name="message">What is wrong with the bytes.</param>
    public ExecutionCheckpointFormatException(string message)
        : this(message, null, null)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ExecutionCheckpointFormatException"/> class.</summary>
    /// <param name="message">What is wrong with the bytes.</param>
    /// <param name="innerException">The underlying failure.</param>
    public ExecutionCheckpointFormatException(string message, Exception innerException)
        : this(message, null, innerException)
    {
    }

    /// <summary>Gets the format version the bytes declare, or <c>null</c> if they are unreadable before that.</summary>
    public int? FoundVersion { get; }

    /// <summary>Gets a value indicating whether the bytes are a checkpoint in a format this server doesn't know.</summary>
    public bool IsOtherVersion => this.FoundVersion is { } v && !ExecutionCheckpointSerializer.CanRead(v);
}

/// <summary>
/// Turns an <see cref="ExecutionCheckpoint"/> into bytes and back (docs/architecture/plans/10-clustering.md).
/// </summary>
/// <remarks>
/// <para>
/// The bytes are the format version (4 bytes, big-endian) followed by the MessagePack body, so
/// <see cref="Deserialize"/> reads the version before it looks at anything else. The definition is the
/// project's workflow JSON; inputs, variables and node outputs go through <see cref="WireValues"/>, which
/// keeps each value's exact CLR type from a closed set of tags and never writes a CLR type name. See
/// <see cref="WireValues"/> for the supported types, for what is refused, and for how shared and
/// self-referencing values behave (copied; a cycle hits the depth cap).
/// </para>
/// <para>
/// The bytes contain secrets in clear text: encrypt them before storing. Changing the layout or the meaning of
/// the body means bumping <see cref="ExecutionCheckpoint.CurrentVersion"/>; the golden payload test fails
/// otherwise. Every older version is still read, and a checkpoint is written in the oldest version that can
/// hold it, so that servers that aren't upgraded yet can read it during a rolling upgrade.
/// </para>
/// </remarks>
public static class ExecutionCheckpointSerializer
{
    private const int VersionLength = sizeof(int);

    /// <summary>The first format; still written for a checkpoint without waits.</summary>
    private const int WithoutWaits = 1;

    private const int WithWaits = 2;

    /// <summary>Whether this server knows a format version.</summary>
    /// <param name="version">The version.</param>
    /// <returns>True when it can be read.</returns>
    public static bool CanRead(int version) => version is >= WithoutWaits and <= ExecutionCheckpoint.CurrentVersion;

    /// <summary>Serializes a checkpoint.</summary>
    /// <param name="checkpoint">The checkpoint.</param>
    /// <returns>The bytes.</returns>
    /// <exception cref="WireSerializationException">A variable, input or node output can't be stored; the message names it and its type.</exception>
    public static byte[] Serialize(ExecutionCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (checkpoint.Version != ExecutionCheckpoint.CurrentVersion)
        {
            throw new ArgumentException(
                $"Only checkpoints of version {ExecutionCheckpoint.CurrentVersion} can be written (got {checkpoint.Version}).",
                nameof(checkpoint));
        }

        var inputs = EncodeAll(checkpoint.Inputs, key => $"input '{key}'");
        var variables = EncodeAll(checkpoint.Variables, key => $"variable '{key}'");
        var outputNodes = checkpoint.NodeOutputs.Keys.ToArray();
        var outputs = outputNodes
            .Select(node => EncodeAll(checkpoint.NodeOutputs[node], key => $"node '{node}' output '{key}'"))
            .ToArray();

        var wire = new ExecutionCheckpointWire(
            checkpoint.ExecutionId,
            checkpoint.Sequence,
            WireValues.ModelToJson(checkpoint.Definition),
            inputs.Keys,
            inputs.Values,
            checkpoint.StartOptions,
            checkpoint.StartedAt.ToString("O", CultureInfo.InvariantCulture),
            variables.Keys,
            variables.Values,
            checkpoint.CompletedNodes.ToArray(),
            checkpoint.FailedNodes.ToArray(),
            checkpoint.SkippedNodes.ToArray(),
            outputNodes,
            outputs.Select(o => o.Keys).ToArray(),
            outputs.Select(o => o.Values).ToArray(),
            checkpoint.InactiveEdges.ToArray(),
            checkpoint.ActivatedNodes.ToArray(),
            checkpoint.RetryAttempts.Keys.ToArray(),
            checkpoint.RetryAttempts.Values.ToArray(),
            checkpoint.StartedNodes.ToArray(),
            checkpoint.NotResumableReason,
            checkpoint.ResumesWithoutProgress);

        var version = checkpoint.Waits.Count == 0 ? WithoutWaits : WithWaits;
        var body = version == WithoutWaits
            ? MessagePackSerializer.Serialize(wire, MsgPack2Setup.WorkflowOptions)
            : MessagePackSerializer.Serialize(
                new ExecutionCheckpointWire2(
                    wire,
                    checkpoint.Waits.Keys.ToArray(),
                    checkpoint.Waits.Values.Select(d => d?.ToString("O", CultureInfo.InvariantCulture)).ToArray()),
                MsgPack2Setup.WorkflowOptions);
        var result = new byte[VersionLength + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(result, version);
        body.CopyTo(result, VersionLength);
        return result;
    }

    /// <summary>Reads a checkpoint.</summary>
    /// <param name="bytes">The bytes from <see cref="Serialize"/>.</param>
    /// <returns>The checkpoint, with every value in its original CLR type.</returns>
    /// <exception cref="ExecutionCheckpointFormatException">The bytes are of an unknown format version, or corrupt or truncated.</exception>
    public static ExecutionCheckpoint Deserialize(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);

        if (bytes.Length < VersionLength)
        {
            throw new ExecutionCheckpointFormatException(
                "The checkpoint is truncated: it is too short to hold a format version.");
        }

        var version = BinaryPrimitives.ReadInt32BigEndian(bytes);
        if (!CanRead(version))
        {
            throw new ExecutionCheckpointFormatException(
                $"The checkpoint has format version {version}; this node reads versions {WithoutWaits} to {ExecutionCheckpoint.CurrentVersion}.",
                version);
        }

        try
        {
            var body = bytes[VersionLength..];
            if (version == WithoutWaits)
            {
                return FromWire(MessagePackSerializer.Deserialize<ExecutionCheckpointWire>(body, MsgPack2Setup.WorkflowOptions));
            }

            var wire = MessagePackSerializer.Deserialize<ExecutionCheckpointWire2>(body, MsgPack2Setup.WorkflowOptions);
            return FromWire(wire.Checkpoint) with { Waits = ReadWaits(wire) };
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            throw new ExecutionCheckpointFormatException(
                $"The checkpoint (format version {version}) is corrupt or truncated: {ex.Message}", version, ex);
        }
    }

    private static bool IsReadFailure(Exception ex) =>
        ex is not (OutOfMemoryException or StackOverflowException or ThreadAbortException);

    private static Dictionary<string, DateTimeOffset?> ReadWaits(ExecutionCheckpointWire2 wire)
    {
        if (wire.WaitNodes.Length != wire.WaitDeadlines.Length)
        {
            throw new InvalidDataException("parallel arrays differ in length");
        }

        var waits = new Dictionary<string, DateTimeOffset?>();
        for (var i = 0; i < wire.WaitNodes.Length; i++)
        {
            waits.Add(
                wire.WaitNodes[i],
                wire.WaitDeadlines[i] is { } deadline
                    ? DateTimeOffset.ParseExact(deadline, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                    : null);
        }

        return waits;
    }

    private static ExecutionCheckpoint FromWire(ExecutionCheckpointWire wire)
    {
        if (wire is null || wire.InputKeys.Length != wire.InputValues.Length ||
            wire.VariableKeys.Length != wire.VariableValues.Length ||
            wire.OutputNodes.Length != wire.OutputKeys.Length || wire.OutputNodes.Length != wire.OutputValues.Length ||
            wire.RetryNodes.Length != wire.RetryCounts.Length)
        {
            throw new InvalidDataException("parallel arrays differ in length");
        }

        var nodeOutputs = new Dictionary<string, IReadOnlyDictionary<string, object?>>();
        for (var i = 0; i < wire.OutputNodes.Length; i++)
        {
            nodeOutputs.Add(wire.OutputNodes[i], DecodeAll(wire.OutputKeys[i], wire.OutputValues[i]));
        }

        var retries = new Dictionary<string, int>();
        for (var i = 0; i < wire.RetryNodes.Length; i++)
        {
            retries.Add(wire.RetryNodes[i], wire.RetryCounts[i]);
        }

        return new ExecutionCheckpoint
        {
            ExecutionId = wire.ExecutionId,
            Sequence = wire.Sequence,
            Definition = (WorkflowDefinition)WireValues.ModelFromJson(wire.Definition, typeof(WorkflowDefinition)),
            Inputs = DecodeAll(wire.InputKeys, wire.InputValues),
            StartOptions = wire.StartOptions,
            StartedAt = DateTimeOffset.ParseExact(wire.StartedAt, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            Variables = DecodeAll(wire.VariableKeys, wire.VariableValues),
            CompletedNodes = wire.CompletedNodes,
            FailedNodes = wire.FailedNodes,
            SkippedNodes = wire.SkippedNodes,
            NodeOutputs = nodeOutputs,
            InactiveEdges = wire.InactiveEdges,
            ActivatedNodes = wire.ActivatedNodes,
            RetryAttempts = retries,
            StartedNodes = wire.StartedNodes,
            NotResumableReason = wire.NotResumableReason,
            ResumesWithoutProgress = wire.ResumesWithoutProgress,
        };
    }

    private static (string[] Keys, WireValue[] Values) EncodeAll(
        IReadOnlyDictionary<string, object?> values,
        Func<string, string> path)
    {
        var keys = new string[values.Count];
        var wires = new WireValue[values.Count];
        var i = 0;
        foreach (var (key, value) in values)
        {
            keys[i] = key;
            wires[i++] = WireValues.Encode(value, path(key), 0);
        }

        return (keys, wires);
    }

    private static Dictionary<string, object?> DecodeAll(string[] keys, WireValue[] values)
    {
        if (keys.Length != values.Length)
        {
            throw new InvalidDataException("keys and values differ in count");
        }

        var result = new Dictionary<string, object?>(keys.Length);
        for (var i = 0; i < keys.Length; i++)
        {
            result.Add(keys[i], WireValues.Decode(values[i], 0));
        }

        return result;
    }
}
