// <copyright file="RenderedPage.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Templates;

using System.Collections.Generic;

/// <summary>What to show. It is plain text in blocks: whoever draws it decides how it looks and has to encode it.</summary>
/// <param name="Title">The headline; empty when the template has none.</param>
/// <param name="Summary">One sentence; empty when the template has none.</param>
/// <param name="Blocks">The blocks, in order.</param>
/// <param name="Problems">What couldn't be shown, and why.</param>
public sealed record RenderedPage(string Title, string Summary, IReadOnlyList<Block> Blocks, IReadOnlyList<TemplateProblem> Problems);

/// <summary>A part of a page.</summary>
public abstract record Block;

/// <summary>A paragraph.</summary>
/// <param name="Text">The text.</param>
public sealed record TextBlock(string Text) : Block;

/// <summary>A highlighted paragraph.</summary>
/// <param name="Text">The text.</param>
public sealed record NoteBlock(string Text) : Block;

/// <summary>A link.</summary>
/// <param name="Text">Its text.</param>
/// <param name="To">Where it goes. Always <c>https</c>.</param>
public sealed record LinkBlock(string Text, Uri To) : Block;

/// <summary>A share of a whole.</summary>
/// <param name="Label">What it is.</param>
/// <param name="Share">1 is all of it. Can be more, or less than 0.</param>
/// <param name="ShareText">The share as text.</param>
public sealed record BarBlock(string Label, decimal Share, string ShareText) : Block;

/// <summary>Large numbers.</summary>
/// <param name="Items">Label and value.</param>
public sealed record FiguresBlock(IReadOnlyList<LabelledValue> Items) : Block;

/// <summary>Pairs of label and value.</summary>
/// <param name="Items">Label and value.</param>
public sealed record FactsBlock(IReadOnlyList<LabelledValue> Items) : Block;

/// <summary>A table with at least one row.</summary>
/// <param name="Headings">The columns.</param>
/// <param name="Rows">The rows, each with a value per column.</param>
/// <param name="More">How many rows were left out.</param>
public sealed record TableBlock(IReadOnlyList<string> Headings, IReadOnlyList<IReadOnlyList<string>> Rows, int More) : Block;

/// <summary>Blocks under a heading.</summary>
/// <param name="Title">The heading.</param>
/// <param name="Blocks">What is below it.</param>
public sealed record SectionBlock(string Title, IReadOnlyList<Block> Blocks) : Block;

/// <summary>A value and what it is.</summary>
/// <param name="Label">What it is.</param>
/// <param name="Value">The value.</param>
public sealed record LabelledValue(string Label, string Value);
