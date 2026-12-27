// <copyright file="Template.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Templates;

using System.Collections.Generic;
using System.Text.Json;

/// <summary>
/// Says which values of a task or request are shown, and how (docs/architecture/plans/12b-templates.md). A template can't contain HTML or
/// code, and rendering it always ends.
/// </summary>
/// <remarks>Never changes after reading, so one can be rendered by many threads at once.</remarks>
public sealed class Template
{
    internal Template(
        IReadOnlyList<Piece> title,
        IReadOnlyList<Piece> summary,
        IReadOnlyDictionary<string, InputKind> inputs,
        IReadOnlyList<Line> body,
        IReadOnlyList<TemplateProblem> problems)
    {
        this.Title = title;
        this.Summary = summary;
        this.Inputs = inputs;
        this.Body = body;
        this.Problems = problems;
    }

    /// <summary>Gets the values the template expects.</summary>
    public IReadOnlyDictionary<string, InputKind> Inputs { get; }

    /// <summary>Gets the lines that couldn't be read. The others are still shown.</summary>
    public IReadOnlyList<TemplateProblem> Problems { get; }

    internal IReadOnlyList<Piece> Title { get; }

    internal IReadOnlyList<Piece> Summary { get; }

    internal IReadOnlyList<Line> Body { get; }

    /// <summary>Reads a template. Never throws for a bad one: see <see cref="Problems"/>.</summary>
    /// <param name="text">The template's text.</param>
    /// <returns>The template.</returns>
    public static Template Read(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new TemplateReader().Read(text);
    }

    /// <summary>Finds the mistakes that can be found without values.</summary>
    /// <param name="parts">The shared parts by name; <c>null</c>: none.</param>
    /// <returns>What is wrong, by line; nothing when it can be used.</returns>
    public IReadOnlyList<TemplateProblem> Check(IReadOnlyDictionary<string, Template>? parts = null)
        => new TemplateChecker(this, parts ?? TemplateLimits.NoParts).Check();

    /// <summary>Fills in values. A value that is missing or can't be used shows as "(missing)" and is reported.</summary>
    /// <param name="data">A JSON object with the values.</param>
    /// <param name="parts">The shared parts by name; <c>null</c>: none.</param>
    /// <returns>What to show.</returns>
    public RenderedPage Render(JsonElement data, IReadOnlyDictionary<string, Template>? parts = null)
        => new TemplateRenderer(this, parts ?? TemplateLimits.NoParts).Render(data);
}

/// <summary>The kind of a value.</summary>
public enum InputKind
{
    /// <summary>Text.</summary>
    Text,

    /// <summary>A number.</summary>
    Number,

    /// <summary>Several values.</summary>
    List,

    /// <summary>Yes or no.</summary>
    YesNo,

    /// <summary>Values with names.</summary>
    Group,
}

/// <summary>Something wrong with a template or its values, in words for its author.</summary>
/// <param name="Line">The line, counted from 1; 0: the values.</param>
/// <param name="Text">What is wrong.</param>
public sealed record TemplateProblem(int Line, string Text);

/// <summary>How much one page can be, so that a template can't use up the server.</summary>
internal static class TemplateLimits
{
    public const int Rows = 200;
    public const int Blocks = 2000;
    public const int Depth = 5;
    public const int Text = 20_000;
    public const int Nesting = 20;
    public const int Size = 500_000;

    public static readonly IReadOnlyDictionary<string, Template> NoParts = new Dictionary<string, Template>();
}
