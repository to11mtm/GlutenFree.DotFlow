// <copyright file="TemplateReader.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Templates;

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>A line that shows something, and what belongs to it.</summary>
internal abstract record Line(int Number);

internal sealed record TextLine(int Number, IReadOnlyList<Piece> Text, bool Note) : Line(Number);

internal sealed record LinkLine(int Number, IReadOnlyList<Piece> Text, IReadOnlyList<Piece> To) : Line(Number);

internal sealed record BarLine(int Number, Value Part, Value Whole, IReadOnlyList<Piece> Label) : Line(Number);

internal sealed record PairsLine(int Number, IReadOnlyList<Pair> Pairs, bool Figures) : Line(Number);

internal sealed record TableLine(int Number, Value List, int? First, IReadOnlyList<Pair> Columns) : Line(Number);

internal sealed record SectionLine(int Number, IReadOnlyList<Piece> Title, IReadOnlyList<Line> Body) : Line(Number);

internal sealed record EachLine(int Number, Value List, IReadOnlyList<Line> Body) : Line(Number);

internal sealed record WhenLine(int Number, Condition If, IReadOnlyList<Line> Body, IReadOnlyList<Line> Otherwise) : Line(Number);

internal sealed record UseLine(int Number, string Part, IReadOnlyDictionary<string, Value> Given) : Line(Number);

internal sealed record Pair(int Number, IReadOnlyList<Piece> Label, IReadOnlyList<Piece> Value);

/// <summary>Reads a template. A line that can't be read is reported and left out; the rest goes on.</summary>
internal sealed partial class TemplateReader
{
    private static readonly string[] Words = ["text", "note", "link", "bar", "figures", "facts", "table", "section", "each", "when", "use", "otherwise"];

    private static readonly Dictionary<string, InputKind> Kinds = new()
    {
        ["text"] = InputKind.Text,
        ["number"] = InputKind.Number,
        ["list"] = InputKind.List,
        ["yes/no"] = InputKind.YesNo,
        ["group"] = InputKind.Group,
    };

    private readonly Dictionary<string, InputKind> inputs = new(StringComparer.Ordinal);
    private readonly List<TemplateProblem> problems = [];
    private IReadOnlyList<Piece> title = [];
    private IReadOnlyList<Piece> summary = [];
    private int deep;

    public Template Read(string text)
    {
        IReadOnlyList<Line> body = [];
        if (text.Length > TemplateLimits.Text)
        {
            this.problems.Add(new TemplateProblem(1, $"a template can have {TemplateLimits.Text} characters"));
        }
        else if (Tree(text) is { Below.Count: > 0 } top)
        {
            body = this.ReadBody(top, true);
        }
        else
        {
            this.problems.Add(new TemplateProblem(1, "the template is empty"));
        }

        return new Template(this.title, this.summary, this.inputs, body, this.problems);
    }

    // What is further in belongs to the line above it.
    private static Node Tree(string text)
    {
        var top = new Node(string.Empty, 0, -1);
        var open = new Stack<Node>([top]);
        var number = 0;
        foreach (var raw in text.Split('\n'))
        {
            number++;
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            var spaced = raw.Replace("\t", "  ", StringComparison.Ordinal);
            var node = new Node(line, number, spaced.Length - spaced.TrimStart().Length);
            while (open.Peek().Indent >= node.Indent)
            {
                open.Pop();
            }

            open.Peek().Below.Add(node);
            open.Push(node);
        }

        return top;
    }

    private static string Need(string rest, string what) => rest.Length > 0 ? rest : throw new TemplateException(what);

    private static void Alone(Node node)
    {
        if (node.Below.Count > 0)
        {
            throw new TemplateException("nothing can be below this line");
        }
    }

    private static List<Pair> Pairs(Node node, string example)
        => node.Below.Count == 0
            ? throw new TemplateException($"add lines below, such as “{example}”")
            : node.Below.Select(n =>
            {
                try
                {
                    var match = EqualsPattern().Match(n.Text);
                    if (!match.Success)
                    {
                        throw new TemplateException($"write “{example}”");
                    }

                    var label = Expressions.Mixed(n.Text[..match.Index].Trim());
                    var value = Expressions.Mixed(n.Text[(match.Index + match.Length)..].Trim());
                    Alone(n);
                    return new Pair(n.Number, label, value);
                }
                catch (TemplateException e) when (e.Line == 0)
                {
                    throw new TemplateException(e.Message, n.Number);
                }
            }).ToList();

    private static LinkLine Link(Node node, string rest)
    {
        Alone(node);
        var at = rest.IndexOf(" to ", StringComparison.Ordinal);
        return at < 1
            ? throw new TemplateException("write “link The offer to {{url}}”")
            : new LinkLine(node.Number, Expressions.Mixed(rest[..at].Trim()), Expressions.Mixed(rest[(at + 4)..].Trim()));
    }

    private static BarLine Bar(Node node, string rest)
    {
        Alone(node);
        var words = rest.Split((char[]?)null, 4, StringSplitOptions.RemoveEmptyEntries);
        return words is [var part, "of", var whole, var label]
            ? new BarLine(node.Number, Expressions.Value(part), Expressions.Value(whole), Expressions.Mixed(label))
            : throw new TemplateException("write “bar amount of budget Share of the budget”");
    }

    private static TableLine Table(Node node, string rest)
    {
        var words = rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var first = 0;
        var good = words.Length == 1
            || (words is [_, "first", var count] && int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out first));
        return good
            ? new TableLine(node.Number, Expressions.Value(words[0]), words.Length == 1 ? null : first, Pairs(node, "Article = {{name}}"))
            : throw new TemplateException("write “table items” or “table items first 5”");
    }

    private static UseLine Use(Node node, string rest)
    {
        Alone(node);
        var (part, values) = Cut(rest);
        if (!PartPattern().IsMatch(part))
        {
            throw new TemplateException("write “use budget amount=amount”");
        }

        var given = new Dictionary<string, Value>(StringComparer.Ordinal);
        foreach (var match in GivenPattern().EnumerateMatches(values))
        {
            var text = values.Substring(match.Index, match.Length);
            var at = text.IndexOf('=', StringComparison.Ordinal);
            given[at < 1 ? throw new TemplateException($"write “{text}=…”") : text[..at]] = Expressions.Value(text[(at + 1)..]);
        }

        return new UseLine(node.Number, part, given);
    }

    private static (string Word, string Tail) Cut(string text)
    {
        var at = text.AsSpan().IndexOfAny(" \t");
        return at < 0 ? (text, string.Empty) : (text[..at], text[at..].Trim());
    }

    private List<Line> ReadBody(Node parent, bool top = false)
    {
        if (parent.Below.Count == 0)
        {
            throw new TemplateException("add something below this line, two spaces further in");
        }

        if (++this.deep > TemplateLimits.Nesting)
        {
            this.deep--;
            throw new TemplateException("this is nested too deeply");
        }

        var lines = new List<Line>();
        foreach (var node in parent.Below)
        {
            var (word, rest) = Cut(node.Text);
            try
            {
                switch (word)
                {
                    case "otherwise":
                        if (rest.Length > 0 || lines is not [.., WhenLine { Otherwise.Count: 0 } when])
                        {
                            throw new TemplateException("“otherwise” belongs right after a “when”");
                        }

                        lines[^1] = when with { Otherwise = this.ReadBody(node) };
                        break;
                    case "input" when top:
                        this.ReadInput(rest);
                        break;
                    case "title" when top:
                        this.title = Expressions.Mixed(rest);
                        break;
                    case "summary" when top:
                        this.summary = Expressions.Mixed(rest);
                        break;
                    default:
                        lines.Add(this.ReadLine(node, word, rest, top));
                        break;
                }
            }
            catch (TemplateException e)
            {
                this.problems.Add(new TemplateProblem(e.Line == 0 ? node.Number : e.Line, e.Message));
            }
        }

        this.deep--;
        return lines;
    }

    private Line ReadLine(Node node, string word, string rest, bool top)
    {
        var number = node.Number;
        switch (word)
        {
            case "text" or "note":
                Alone(node);
                return new TextLine(number, Expressions.Mixed(Need(rest, $"write the text after “{word}”")), word == "note");
            case "link":
                return Link(node, rest);
            case "bar":
                return Bar(node, rest);
            case "figures":
                return new PairsLine(number, Pairs(node, "cost = {{amount | money}}"), true);
            case "facts":
                return new PairsLine(number, Pairs(node, "Supplier = {{supplier}}"), false);
            case "table":
                return Table(node, rest);
            case "section":
                return new SectionLine(number, Expressions.Mixed(Need(rest, "write a heading after “section”")), this.ReadBody(node));
            case "each":
                return new EachLine(number, Expressions.Value(Need(rest, "write “each items”")), this.ReadBody(node));
            case "when":
                return new WhenLine(number, Expressions.Condition(Need(rest, "write a condition, such as “when amount > 1000”")), this.ReadBody(node), []);
            case "use":
                return Use(node, rest);
            default:
                throw new TemplateException($"I don’t know “{word}”. A line starts with: {string.Join(", ", Words)}{(top ? ", input, title, summary" : string.Empty)}");
        }
    }

    private void ReadInput(string rest)
    {
        if (rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is not [var name, var word]
            || !NamePattern().IsMatch(name)
            || !Kinds.TryGetValue(word, out var kind))
        {
            throw new TemplateException($"write “input amount number”. Kinds: {string.Join(", ", Kinds.Keys)}");
        }

        if (!this.inputs.TryAdd(name, kind))
        {
            throw new TemplateException($"“{name}” is there twice");
        }
    }

    [GeneratedRegex(@"\s=\s", RegexOptions.CultureInvariant)]
    private static partial Regex EqualsPattern();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"\A[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex PartPattern();

    [GeneratedRegex(@"'[^']*'|[^\s']+(?:'[^']*')?", RegexOptions.CultureInvariant)]
    private static partial Regex GivenPattern();

    private sealed record Node(string Text, int Number, int Indent)
    {
        public List<Node> Below { get; } = [];
    }
}
