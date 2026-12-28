// <copyright file="TypeFolder.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Types;

using System.Collections.Generic;
using System.IO;
using System.Linq;

/// <summary>
/// Reads task types from a folder that can be kept in Git: a folder for each type with <c>type.json</c> and <c>page.template</c>, and a
/// folder <c>parts</c> with shared parts.
/// </summary>
public static class TypeFolder
{
    /// <summary>Reads all types.</summary>
    /// <param name="folder">The folder.</param>
    /// <returns>The types as they are written, each with the parts that its page uses.</returns>
    public static IReadOnlyList<(string Folder, TypeSource Source)> Read(string folder)
    {
        var parts = Path.Combine(folder, "parts") is var p && Directory.Exists(p)
            ? Directory.GetFiles(p, "*.template").ToDictionary(f => Path.GetFileNameWithoutExtension(f), File.ReadAllText, StringComparer.Ordinal)
            : [];
        return [.. Directory.GetDirectories(folder).Order(StringComparer.Ordinal).Where(d => File.Exists(Path.Combine(d, "type.json"))).Select(d =>
        {
            var page = File.ReadAllText(Path.Combine(d, "page.template"));
            return (Path.GetFileName(d), new TypeSource(File.ReadAllText(Path.Combine(d, "type.json")), page, Used(page, parts)));
        })];
    }

    // Only the parts that are used: changing another one must not make a new version.
    private static Dictionary<string, string> Used(string page, IReadOnlyDictionary<string, string> all)
    {
        var used = new Dictionary<string, string>(StringComparer.Ordinal);
        var look = new Queue<string>([page]);
        while (look.TryDequeue(out var text))
        {
            foreach (var line in text.Split('\n').Select(l => l.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
            {
                if (line is ["use", var name, ..] && all.TryGetValue(name, out var part) && used.TryAdd(name, part))
                {
                    look.Enqueue(part);
                }
            }
        }

        return used;
    }
}
