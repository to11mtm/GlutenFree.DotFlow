// <copyright file="TemplateChecker.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Templates;

using System.Collections.Generic;
using System.Linq;

/// <summary>Looks for mistakes without values: names that aren't inputs, and parts that don't exist or get the wrong values.</summary>
internal sealed class TemplateChecker(Template template, IReadOnlyDictionary<string, Template> parts)
{
    private readonly HashSet<TemplateProblem> problems = [.. template.Problems];

    public IReadOnlyList<TemplateProblem> Check()
    {
        this.Pieces(template.Title, 1, false);
        this.Pieces(template.Summary, 1, false);
        this.Lines(template.Body, false);
        return this.problems.OrderBy(p => p.Line).ToList();
    }

    // Inside a list, a name can belong to its items, and nobody knows their names.
    private void Name(Operand operand, int line, bool inList)
    {
        if (!inList && operand.Path?.Split('.')[0] is { } name && !template.Inputs.ContainsKey(name))
        {
            this.problems.Add(new TemplateProblem(line, $"“{name}” isn’t an input. Add “input {name} text” or correct the name"));
        }
    }

    private void Of(Value value, int line, bool inList)
    {
        this.Name(value.Of, line, inList);
        foreach (var argument in value.Formats.SelectMany(f => f.Arguments))
        {
            this.Name(argument, line, inList);
        }
    }

    private void Pieces(IReadOnlyList<Piece> pieces, int line, bool inList)
    {
        foreach (var piece in pieces)
        {
            if (piece.Value is { } value)
            {
                this.Of(value, line, inList);
            }
        }
    }

    private void Pairs(IReadOnlyList<Pair> pairs, bool inList, bool valueInList)
    {
        foreach (var pair in pairs)
        {
            this.Pieces(pair.Label, pair.Number, inList);
            this.Pieces(pair.Value, pair.Number, valueInList);
        }
    }

    private void If(Condition condition, int line, bool inList)
    {
        switch (condition)
        {
            case Not c:
                this.If(c.Inner, line, inList);
                break;
            case AllOf { Inner: var inner }:
                inner.ToList().ForEach(c => this.If(c, line, inList));
                break;
            case AnyOf { Inner: var inner }:
                inner.ToList().ForEach(c => this.If(c, line, inList));
                break;
            case Has c:
                this.Name(c.Of, line, inList);
                break;
            case Compare c:
                this.Of(c.Left, line, inList);
                if (c.Right is not null)
                {
                    this.Of(c.Right, line, inList);
                }

                break;
        }
    }

    private void Lines(IReadOnlyList<Line> lines, bool inList)
    {
        foreach (var line in lines)
        {
            switch (line)
            {
                case TextLine l:
                    this.Pieces(l.Text, l.Number, inList);
                    break;
                case LinkLine l:
                    this.Pieces(l.Text, l.Number, inList);
                    this.Pieces(l.To, l.Number, inList);
                    break;
                case BarLine l:
                    this.Of(l.Part, l.Number, inList);
                    this.Of(l.Whole, l.Number, inList);
                    this.Pieces(l.Label, l.Number, inList);
                    break;
                case PairsLine l:
                    this.Pairs(l.Pairs, inList, inList);
                    break;
                case TableLine l:
                    this.Of(l.List, l.Number, inList);
                    this.Pairs(l.Columns, inList, true);
                    break;
                case SectionLine l:
                    this.Pieces(l.Title, l.Number, inList);
                    this.Lines(l.Body, inList);
                    break;
                case EachLine l:
                    this.Of(l.List, l.Number, inList);
                    this.Lines(l.Body, true);
                    break;
                case WhenLine l:
                    this.If(l.If, l.Number, inList);
                    this.Lines(l.Body, inList);
                    this.Lines(l.Otherwise, inList);
                    break;
                case UseLine l:
                    this.Part(l, inList);
                    break;
            }
        }
    }

    private void Part(UseLine line, bool inList)
    {
        foreach (var value in line.Given.Values)
        {
            this.Of(value, line.Number, inList);
        }

        if (!parts.TryGetValue(line.Part, out var part))
        {
            this.problems.Add(new TemplateProblem(line.Number, $"there is no part “{line.Part}”"));
            return;
        }

        foreach (var name in line.Given.Keys.Where(k => !part.Inputs.ContainsKey(k)))
        {
            this.problems.Add(new TemplateProblem(line.Number, $"the part “{line.Part}” has no input “{name}”"));
        }

        foreach (var name in part.Inputs.Keys.Where(k => !line.Given.ContainsKey(k)))
        {
            this.problems.Add(new TemplateProblem(line.Number, $"the part “{line.Part}” also needs “{name}=…”"));
        }
    }
}
