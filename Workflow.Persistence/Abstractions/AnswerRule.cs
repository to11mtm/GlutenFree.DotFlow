// <copyright file="AnswerRule.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Abstractions;

/// <summary>Says how messages of a source answer the waits of a type. All parts but the source are expressions over <c>body</c>, <c>headers</c> and <c>query</c>.</summary>
/// <param name="Source">The source.</param>
/// <param name="ReferenceFrom">Where the wait's reference is, such as <c>body.reference</c>.</param>
/// <param name="OnlyIf">Which messages are answers; <c>null</c>: all.</param>
/// <param name="AnswerFrom">What the run gets; <c>null</c>: the body.</param>
/// <param name="YesIf">When it is a yes; <c>null</c>: the answer says so itself, with <c>approved</c>.</param>
/// <param name="NoIf">When it is a no. Needed with <paramref name="YesIf"/>.</param>
public sealed record AnswerRule(
    string Source, string ReferenceFrom, string? OnlyIf = null, string? AnswerFrom = null, string? YesIf = null, string? NoIf = null)
{
    /// <summary>The way in which answers of a source come (<see cref="WaitWays"/>).</summary>
    /// <param name="source">The source.</param>
    /// <returns>The way.</returns>
    public static string WayOf(string source) => WaitWays.SourcePrefix + source;
}
