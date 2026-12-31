// <copyright file="ValueText.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Binding;

using System;
using System.Collections;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// How a value looks when a reference puts it inside a longer text, such as <c>"Data: {{input}}"</c>. The same on every
/// server, whatever its language.
/// </summary>
public static class ValueText
{
    private static readonly JsonSerializerOptions Json = new()
    {
        // The text isn't HTML, so ü and < stay readable.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    /// <summary>Writes a value as text.</summary>
    /// <param name="value">The value.</param>
    /// <returns>
    /// Text as it is, objects and lists as compact JSON, <c>true</c> or <c>false</c>, numbers with a point, dates as in
    /// ISO 8601, bytes as Base64, and nothing for null.
    /// </returns>
    /// <exception cref="InvalidOperationException">The value can't be written as JSON, such as an object that contains itself.</exception>
    public static string Of(object? value) => value switch
    {
        null => string.Empty,
        string text => text,
        bool on => on ? "true" : "false",
        JsonElement { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => string.Empty,
        JsonElement { ValueKind: JsonValueKind.String } json => json.GetString()!,
        DateTime or DateTimeOffset or DateOnly or TimeOnly => ToJson(value).Trim('"'),
        byte[] bytes => Convert.ToBase64String(bytes),
        JsonElement or IEnumerable => ToJson(value),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => HasOwnText(value.GetType()) ? value.ToString() ?? string.Empty : ToJson(value),
    };

    /// <summary>How a text looks inside an object that <see cref="Of"/> writes, without the quotes around it.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The text with quotes, line breaks and such escaped.</returns>
    public static string InsideJson(string text) => JsonSerializer.Serialize(text, Json)[1..^1];

    /// <summary>Whether <c>ToString</c> says more than the type's name, as for an address. A record's lists its properties, so that is no.</summary>
    private static bool HasOwnText(Type type)
        => type.GetMethod(nameof(ToString), Type.EmptyTypes)?.DeclaringType is { } declaring
           && declaring != typeof(object)
           && declaring != typeof(ValueType)
           && type.GetMethod("<Clone>$") is null;

    private static string ToJson(object value)
    {
        try
        {
            return JsonSerializer.Serialize(value, value.GetType(), Json);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new InvalidOperationException($"a value of type '{value.GetType().Name}' can't be written into a text: {ex.Message}", ex);
        }
    }
}
