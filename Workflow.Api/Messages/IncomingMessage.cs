// <copyright file="IncomingMessage.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Messages;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

/// <summary>A message as rules see it, whatever it came by.</summary>
/// <param name="Body">The JSON, or a text.</param>
/// <param name="Headers">The headers that may be seen, with names in lower case.</param>
/// <param name="Query">The query of a webhook's address.</param>
/// <param name="ReceivedAt">When it came.</param>
public sealed record IncomingMessage(
    JsonElement Body, IReadOnlyDictionary<string, string> Headers, IReadOnlyDictionary<string, string> Query, DateTimeOffset ReceivedAt)
{
    /// <summary>The most bytes a message can have.</summary>
    public const int MaxBytes = 1024 * 1024;

    /// <summary>The form that is kept.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Reads a body: JSON if it is, otherwise a text.</summary>
    /// <param name="bytes">The bytes.</param>
    /// <returns>The body.</returns>
    public static JsonElement Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Trim(" \t\r\n"u8).Length == 0)
        {
            return JsonSerializer.SerializeToElement<object?>(null);
        }

        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 32 });
            var body = JsonElement.ParseValue(ref reader);
            if (!reader.Read())
            {
                return body;
            }
        }
        catch (JsonException)
        {
            // A text then.
        }

        return JsonSerializer.SerializeToElement(System.Text.Encoding.UTF8.GetString(bytes));
    }

    /// <summary>Gets what expressions can use.</summary>
    /// <returns>The names and their values.</returns>
    public Dictionary<string, object?> ToVariables() => new()
    {
        ["body"] = ToObject(this.Body),
        ["headers"] = this.Headers.ToDictionary(h => h.Key, h => (object?)h.Value),
        ["query"] = this.Query.ToDictionary(q => q.Key, q => (object?)q.Value),
    };

    /// <summary>Turns JSON into the objects that runs work with.</summary>
    /// <param name="value">The JSON.</param>
    /// <returns>The value.</returns>
    public static object? ToObject(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => ToDictionary(value),
        JsonValueKind.Array => value.EnumerateArray().Select(ToObject).ToList(),
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.TryGetInt64(out var number) ? number : value.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    // The last one wins when a name is there twice, as in JavaScript.
    private static Dictionary<string, object?> ToDictionary(JsonElement value)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            result[property.Name] = ToObject(property.Value);
        }

        return result;
    }
}
