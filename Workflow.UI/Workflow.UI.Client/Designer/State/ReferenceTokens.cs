// <copyright file="ReferenceTokens.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.UI.Client.Designer.State;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>Finds what can be a reference inside an expression, such as <c>request-1.statusCode == 200</c>.</summary>
/// <remarks>
/// A hyphen can be part of a node's name or a minus, and only the nodes that exist tell which. So a token lists every
/// possible reading, and the caller takes the first one that is real. A copy of the one in <c>Workflow.Modules</c>.
/// </remarks>
internal static class ReferenceTokens
{
    private static readonly Regex Plain = new(
        @"[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z0-9_]+)+",
        RegexOptions.Compiled);

    private static readonly Regex Hyphenated = new(
        @"(?<![A-Za-z0-9_$.])[A-Za-z_][A-Za-z0-9_]*(?:-[A-Za-z0-9_]+)+(?:\.[A-Za-z0-9_]+)+",
        RegexOptions.Compiled);

    /// <summary>Quoted text. A template literal is matched too, so that quotes in it don't count, but it can hold code.</summary>
    private static readonly Regex Quoted = new(
        @"(?<text>""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*')|`(?:\\.|[^`\\])*`",
        RegexOptions.Compiled | RegexOptions.Singleline);

    /// <summary>Finds the tokens in an expression, in order.</summary>
    /// <param name="expression">The expression, without braces.</param>
    /// <returns>The tokens. They depend on the text only.</returns>
    public static IReadOnlyList<ReferenceToken> In(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);

        var hyphenated = Hyphenated.Matches(expression);
        var quoted = hyphenated.Count == 0
            ? []
            : Quoted.Matches(expression).Where(q => q.Groups["text"].Success).ToList();
        var tokens = hyphenated
            .Where(m => !quoted.Any(q => m.Index > q.Index && m.Index < q.Index + q.Length))
            .Select(m => new ReferenceToken(m.Index, m.Length, Readings(m.Value)))
            .ToList();
        var plain = Plain.Matches(expression)
            .Where(m => !tokens.Any(t => m.Index >= t.Start && m.Index < t.End))
            .Select(m => new ReferenceToken(m.Index, m.Length, [m.Value]))
            .ToList();

        return tokens.Count == 0 ? plain : tokens.Concat(plain).OrderBy(t => t.Start).ToList();
    }

    /// <summary><c>a-b-1.x</c>, <c>b-1.x</c>: the whole, then what is left after each minus.</summary>
    private static List<string> Readings(string text)
    {
        var readings = new List<string> { text };
        var path = text.IndexOf('.', StringComparison.Ordinal);
        for (var i = text.IndexOf('-', StringComparison.Ordinal); i >= 0 && i < path; i = text.IndexOf('-', i + 1))
        {
            if (!char.IsAsciiDigit(text[i + 1]))
            {
                readings.Add(text[(i + 1)..]);
            }
        }

        return readings;
    }
}

/// <summary>A possible reference in an expression.</summary>
/// <param name="Start">Where it starts.</param>
/// <param name="Length">Its length.</param>
/// <param name="Readings">What it can mean, longest first. Each one ends where the token ends.</param>
internal sealed record ReferenceToken(int Start, int Length, IReadOnlyList<string> Readings)
{
    /// <summary>Gets where it ends.</summary>
    public int End => this.Start + this.Length;

    /// <summary>
    /// Gets a value indicating whether this can't be a subtraction: in <c>request-1.body</c>, <c>1.body</c> isn't a number.
    /// </summary>
    public bool MustBeName
    {
        get
        {
            var text = this.Readings[0];
            var path = text.IndexOf('.', StringComparison.Ordinal);
            var hyphen = text.LastIndexOf('-', path);
            return hyphen >= 0 && char.IsAsciiDigit(text[hyphen + 1]) && !char.IsAsciiDigit(text[path + 1]);
        }
    }

    /// <summary>The part of a reading before the first dot.</summary>
    /// <param name="reading">The reading.</param>
    /// <returns>The name.</returns>
    public static string RootOf(string reading) => reading[..reading.IndexOf('.', StringComparison.Ordinal)];

    /// <summary>
    /// The first reading with a hyphen in its name that names a node. Not <c>count-1.5</c>, even if there is a node
    /// <c>count-1</c>.
    /// </summary>
    /// <param name="isNode">Whether a node has this name.</param>
    /// <returns>The reading, or null.</returns>
    public string? HyphenatedNode(Func<string, bool> isNode)
        => this.Readings.FirstOrDefault(r =>
            RootOf(r).Contains('-', StringComparison.Ordinal)
            && !char.IsAsciiDigit(r[r.IndexOf('.', StringComparison.Ordinal) + 1])
            && isNode(RootOf(r)));
}
