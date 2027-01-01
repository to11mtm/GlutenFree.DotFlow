// <copyright file="StartReference.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Execution;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Workflow.Engine.Messages;
using Workflow.Persistence.Models;

/// <summary>What a caller told about the run it starts, beside the inputs.</summary>
/// <param name="Target">What the caller asked to run, in the caller's words: a workflow id, or a name and version.</param>
/// <param name="IdempotencyKey">The same key again is the same run.</param>
/// <param name="CorrelationId">The caller's own reference.</param>
/// <param name="OnBehalfOf">The person the calling system acts for.</param>
/// <param name="Callback">The name of the endpoint to tell when the run ends.</param>
public sealed record StartReference(string Target, string? IdempotencyKey = null, string? CorrelationId = null, string? OnBehalfOf = null, string? Callback = null)
{
    /// <summary>
    /// Gets a value indicating whether the key alone says that a request is the same. A message that is delivered again has the same id, but
    /// can have other headers, such as the time of the delivery.
    /// </summary>
    public bool KeyIsEnough { get; init; }

    /// <summary>What is kept with the run.</summary>
    /// <param name="inputs">The inputs.</param>
    /// <param name="options">The start options, with the caller.</param>
    /// <param name="revision">The revision asked for.</param>
    /// <returns>The part of the run's record; <c>null</c> when the caller told nothing.</returns>
    internal RunRequest? ToRecord(IReadOnlyDictionary<string, object?> inputs, ExecutionStartOptions options, int? revision)
    {
        if (this.IdempotencyKey is null)
        {
            return this is { CorrelationId: null, OnBehalfOf: null, Callback: null } ? null : new RunRequest(this.CorrelationId, this.OnBehalfOf, Callback: this.Callback);
        }

        var salt = RandomNumberGenerator.GetBytes(16);
        return new RunRequest(
            this.CorrelationId,
            this.OnBehalfOf,
            new RequestKey(CallerOf(options), this.IdempotencyKey, Convert.ToHexString(salt), this.Hash(salt, inputs, options, revision)),
            this.Callback);
    }

    /// <summary>Whether a run was started by this same request.</summary>
    /// <param name="known">The key as kept with the run.</param>
    /// <param name="inputs">The inputs.</param>
    /// <param name="options">The start options.</param>
    /// <param name="revision">The revision asked for.</param>
    /// <returns><c>false</c> when the key was used for something else.</returns>
    internal bool IsSameAs(RequestKey known, IReadOnlyDictionary<string, object?> inputs, ExecutionStartOptions options, int? revision)
        => this.KeyIsEnough || this.Hash(Convert.FromHexString(known.Salt), inputs, options, revision) == known.Hash;

    /// <summary>Whose key it is.</summary>
    /// <param name="options">The start options.</param>
    /// <returns>The caller, as recorded with the run.</returns>
    internal static string CallerOf(ExecutionStartOptions? options) => string.IsNullOrWhiteSpace(options?.CallerId) ? "system" : options.CallerId;

    // Everything that makes a difference to the run or its record.
    private string Hash(byte[] salt, IReadOnlyDictionary<string, object?> inputs, ExecutionStartOptions options, int? revision)
    {
        using var content = new MemoryStream();
        using (var json = new Utf8JsonWriter(content))
        {
            Write(json, JsonSerializer.SerializeToElement(new
            {
                target = this.Target,
                revision,
                writeMode = options.VariableWriteMode.ToString(),
                correlationId = this.CorrelationId,
                onBehalfOf = this.OnBehalfOf,
                callback = this.Callback,
                inputs,
            }));
        }

        return Convert.ToHexString(HMACSHA256.HashData(salt, content.ToArray()));
    }

    // The order of properties means nothing in JSON, and a caller that repeats a request may build it anew.
    private static void Write(Utf8JsonWriter json, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                json.WriteStartObject();
                foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    json.WritePropertyName(property.Name);
                    Write(json, property.Value);
                }

                json.WriteEndObject();
                break;

            case JsonValueKind.Array:
                json.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                {
                    Write(json, item);
                }

                json.WriteEndArray();
                break;

            default:
                value.WriteTo(json);
                break;
        }
    }
}
