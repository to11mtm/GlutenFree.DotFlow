// <copyright file="Fingerprint.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Core;

using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

/// <summary>Says in a few letters what was decided about, so that a caller notices when it is about to use something else.</summary>
public static class Fingerprint
{
    /// <summary>Makes the fingerprint of a task.</summary>
    /// <param name="values">The values exactly as they were sent.</param>
    /// <param name="template">The template that shows them.</param>
    /// <param name="parts">The shared parts by name.</param>
    /// <returns><c>sha256:</c> and 64 lower-case hexadecimal digits.</returns>
    public static string Of(ReadOnlySpan<byte> values, string template, IReadOnlyDictionary<string, string> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Add(hash, values);
        Add(hash, Encoding.UTF8.GetBytes(template));
        foreach (var (name, text) in parts.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            Add(hash, Encoding.UTF8.GetBytes(name));
            Add(hash, Encoding.UTF8.GetBytes(text));
        }

        return "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    // With its length first: otherwise moving a letter from one part to the next would change nothing.
    private static void Add(IncrementalHash hash, ReadOnlySpan<byte> bytes)
    {
        Span<byte> length = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }
}
