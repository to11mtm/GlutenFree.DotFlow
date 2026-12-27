// <copyright file="RunOutputs.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Actors;

using System;
using System.Collections.Generic;
using System.Text.Json;

/// <summary>Turns the outputs of a run's end nodes into what its record keeps.</summary>
internal static class RunOutputs
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Makes the outputs safe to store: plain JSON, with secrets hidden, named <c>{nodeId}.{port}</c>.</summary>
    /// <param name="endNodes">The outputs of each end node.</param>
    /// <param name="secrets">What to hide.</param>
    /// <returns>The outputs; storing them can't fail for want of a serialiser.</returns>
    /// <exception cref="Exception">A value can't be serialised (whatever its own code throws).</exception>
    /// <remarks>
    /// JSON first, because the redactor can't look into objects of other types. Per node, because a port that is
    /// named like a secret is recognised only without the node's name in front of it.
    /// </remarks>
    public static Dictionary<string, object?> ToStored(
        IEnumerable<KeyValuePair<string, Dictionary<string, object?>>> endNodes,
        SecretRedactor secrets)
    {
        var stored = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (nodeId, outputs) in endNodes)
        {
            var json = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (port, value) in outputs)
            {
                json[port] = JsonSerializer.SerializeToElement(value, Options);
            }

            foreach (var (port, value) in secrets.Map(json)!)
            {
                stored[$"{nodeId}.{port}"] = value;
            }
        }

        return stored;
    }
}
