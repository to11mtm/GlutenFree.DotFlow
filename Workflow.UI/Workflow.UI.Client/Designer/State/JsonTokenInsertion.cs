// <copyright file="JsonTokenInsertion.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.UI.Client.Designer.State;

using System;
using System.Text.Json;

/// <summary>Puts a <c>{{…}}</c> into JSON text at the cursor so that the text stays JSON.</summary>
public static class JsonTokenInsertion
{
    /// <summary>What to replace in the text.</summary>
    /// <param name="Start">Where the replaced part starts.</param>
    /// <param name="End">Where it ends.</param>
    /// <param name="Text">What comes in its place.</param>
    public sealed record Edit(int Start, int End, string Text);

    /// <summary>Works out the edit: inside a text the token alone, elsewhere as a text of its own.</summary>
    /// <param name="json">The editor's text; it may be unfinished.</param>
    /// <param name="start">The start of the selection.</param>
    /// <param name="end">The end of the selection.</param>
    /// <param name="token">The token.</param>
    /// <returns>The edit, or null when valid JSON would become invalid because no value can stand there.</returns>
    public static Edit? At(string json, int start, int end, string token)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(token);

        var quoted = JsonSerializer.Serialize(token, Options);
        if (json.Trim() is "" or "null")
        {
            return new Edit(0, json.Length, quoted);
        }

        start = Math.Clamp(start, 0, json.Length);
        end = Math.Clamp(end, start, json.Length);
        var edit = new Edit(start, end, IsInsideText(json, start) ? quoted[1..^1] : quoted);
        var result = string.Concat(json.AsSpan(0, start), edit.Text, json.AsSpan(end));
        return IsValid(json) && !IsValid(result) ? null : edit;
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static bool IsInsideText(string json, int position)
    {
        var inside = false;
        for (var i = 0; i < position; i++)
        {
            if (inside && json[i] == '\\')
            {
                i++;
            }
            else if (json[i] == '"')
            {
                inside = !inside;
            }
        }

        return inside;
    }

    private static bool IsValid(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
