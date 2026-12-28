// <copyright file="KeyText.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data;

/// <summary>Texts that rows are found by.</summary>
internal static class KeyText
{
    /// <summary>
    /// Whether a text can be a key. SQL Server ignores spaces at the end when it compares, whatever the collation, so <c>"a "</c> would find,
    /// change or delete what belongs to <c>"a"</c>.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>Whether it can be stored; if not, there is nothing under it.</returns>
    public static bool IsPossible(string text) => !text.EndsWith(' ');

    /// <summary>Refuses a text that can't be a key.</summary>
    /// <param name="text">The text.</param>
    /// <param name="what">What it is, for the message.</param>
    public static void Require(string text, string what)
    {
        if (!IsPossible(text))
        {
            throw new ArgumentException($"SQL Server can't store a {what} that ends with a space: '{text}'.", nameof(text));
        }
    }

    /// <summary>The form of an id that ignores case. Made here and not by the server, whose rules depend on collations.</summary>
    /// <param name="id">The id.</param>
    /// <returns>The key.</returns>
    public static string IgnoringCase(string id) => id.ToLowerInvariant();
}
