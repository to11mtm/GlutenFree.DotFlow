// <copyright file="TemplateRenderer.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Templates;

using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

/// <summary>Renders one template once.</summary>
internal sealed class TemplateRenderer
{
    private const string Missing = "(missing)";

    // A value that wasn't given is null. This one is a value that can't be used; that was reported already.
    private static readonly object Unusable = new();

    private readonly Template template;
    private readonly IReadOnlyDictionary<string, Template> parts;
    private readonly List<TemplateProblem> problems;
    private int blocks;
    private int size;

    public TemplateRenderer(Template template, IReadOnlyDictionary<string, Template> parts)
    {
        this.template = template;
        this.parts = parts;
        this.problems = [.. template.Problems];
    }

    private bool Full => this.size > TemplateLimits.Size;

    public RenderedPage Render(JsonElement data)
    {
        var values = Convert(data) as Dictionary<string, object?> ?? [];
        foreach (var (name, kind) in this.template.Inputs)
        {
            if (values.GetValueOrDefault(name) is { } value && !Fits(value, kind))
            {
                this.Report(0, $"“{name}” should be {(kind == InputKind.YesNo ? "yes or no" : "a " + kind.ToString().ToLowerInvariant())}");
            }
        }

        var scope = new Scope(values, null);
        var blocks = new List<Block>();
        this.Run(this.template.Body, scope, 0, blocks);
        return new RenderedPage(this.Words(this.template.Title, scope, 0), this.Words(this.template.Summary, scope, 0), blocks, this.problems);
    }

    private static object? Convert(JsonElement json) => json.ValueKind switch
    {
        JsonValueKind.String => json.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,

        // One that doesn't fit is shown as it is, and can't be calculated with.
        JsonValueKind.Number => json.TryGetDecimal(out var number) ? number : json.GetRawText(),
        JsonValueKind.Array => json.EnumerateArray().Select(Convert).ToList(),
        JsonValueKind.Object => Group(json),
        _ => null,
    };

    private static Dictionary<string, object?> Group(JsonElement json)
    {
        var group = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in json.EnumerateObject())
        {
            group[property.Name] = Convert(property.Value);
        }

        return group;
    }

    private static bool Fits(object value, InputKind kind) => kind switch
    {
        InputKind.Text => value is string or decimal or bool,
        InputKind.Number => value is decimal,
        InputKind.List => value is List<object?>,
        InputKind.YesNo => value is bool,
        _ => value is Dictionary<string, object?>,
    };

    private static object? Look(Operand operand, Scope scope)
    {
        if (operand.Path is null)
        {
            return operand.Constant;
        }

        var names = operand.Path.Split('.');
        for (var s = scope; s is not null; s = s.Outer)
        {
            if (s.Values.TryGetValue(names[0], out var value))
            {
                foreach (var name in names.Skip(1))
                {
                    if (value is not Dictionary<string, object?> group || !group.TryGetValue(name, out value))
                    {
                        return null;
                    }
                }

                return value;
            }
        }

        return null;
    }

    private static bool Same(object? a, object? b)
    {
        if (a is not decimal && b is not decimal)
        {
            return TemplateFormats.Show(a) == TemplateFormats.Show(b);
        }

        try
        {
            return TemplateFormats.Number(a) == TemplateFormats.Number(b);
        }
        catch (TemplateException)
        {
            return false;
        }
    }

    private static Scope Row(object? item, Scope outer)
    {
        var values = item is Dictionary<string, object?> group ? new Dictionary<string, object?>(group, StringComparer.Ordinal) : new Dictionary<string, object?>(StringComparer.Ordinal);
        values["item"] = item;
        return new Scope(values, outer);
    }

    private void Report(int line, string text)
    {
        var problem = new TemplateProblem(line, text);
        if (!this.problems.Contains(problem))
        {
            this.problems.Add(problem);
        }
    }

    private object? Calculate(Value value, Scope scope, int line)
    {
        var result = Look(value.Of, scope);
        foreach (var format in value.Formats)
        {
            if (format.Name == "default")
            {
                result = result is null or "" ? Look(format.Arguments[0], scope) : result;
                continue;
            }

            if (result is null)
            {
                continue;
            }

            var arguments = format.Arguments.Select(a => Look(a, scope)).ToList();
            if (arguments.IndexOf(null) is >= 0 and var missing)
            {
                this.Report(line, $"“{format.Arguments[missing].Path}” wasn’t given");
                return Unusable;
            }

            try
            {
                result = TemplateFormats.Known[format.Name].Apply(result, arguments);
            }
            catch (TemplateException e)
            {
                this.Report(line, e.Message);
                return Unusable;
            }
        }

        if (result is null)
        {
            this.Report(line, $"“{value.Of.Path}” wasn’t given");
            return Unusable;
        }

        return result;
    }

    private string Words(IReadOnlyList<Piece> pieces, Scope scope, int line)
    {
        if (this.Full)
        {
            return string.Empty;
        }

        var text = new StringBuilder();
        foreach (var piece in pieces)
        {
            if (piece.Value is null)
            {
                text.Append(piece.Text);
                continue;
            }

            var value = this.Calculate(piece.Value, scope, line);
            try
            {
                text.Append(ReferenceEquals(value, Unusable) ? Missing : TemplateFormats.Show(value));
            }
            catch (TemplateException e)
            {
                this.Report(line, e.Message);
                text.Append(Missing);
            }
        }

        this.size += text.Length + 1;
        if (this.Full)
        {
            this.Report(line, "this page is too long");
        }

        return text.ToString();
    }

    private bool Holds(Condition condition, Scope scope, int line)
    {
        switch (condition)
        {
            case Not c:
                return !this.Holds(c.Inner, scope, line);
            case AllOf c:
                return c.Inner.All(i => this.Holds(i, scope, line));
            case AnyOf c:
                return c.Inner.Any(i => this.Holds(i, scope, line));
            case Has c:
                return Look(c.Of, scope) is not (null or "" or List<object?> { Count: 0 });
        }

        var compare = (Compare)condition;
        var left = this.Calculate(compare.Left, scope, line);
        if (ReferenceEquals(left, Unusable))
        {
            return false;
        }

        if (compare.Right is null)
        {
            return left is not (false or "" or 0m or List<object?> { Count: 0 });
        }

        var right = this.Calculate(compare.Right, scope, line);
        if (ReferenceEquals(right, Unusable))
        {
            return false;
        }

        try
        {
            return compare.Operator switch
            {
                "=" => Same(left, right),
                "!=" => !Same(left, right),
                ">" => TemplateFormats.Number(left) > TemplateFormats.Number(right),
                "<" => TemplateFormats.Number(left) < TemplateFormats.Number(right),
                ">=" => TemplateFormats.Number(left) >= TemplateFormats.Number(right),
                "<=" => TemplateFormats.Number(left) <= TemplateFormats.Number(right),
                _ => throw new TemplateException($"I don’t understand “{compare.Operator}” here"),
            };
        }
        catch (TemplateException e)
        {
            this.Report(line, e.Message);
            return false;
        }
    }

    private List<object?>? List(Value value, Scope scope, int line)
    {
        var result = this.Calculate(value, scope, line);
        if (result is not List<object?> && !ReferenceEquals(result, Unusable))
        {
            this.Report(line, "this isn’t a list");
        }

        return result as List<object?>;
    }

    private void Run(IReadOnlyList<Line> lines, Scope scope, int depth, List<Block> to)
    {
        foreach (var line in lines)
        {
            if (this.Full)
            {
                return;
            }

            if (++this.blocks > TemplateLimits.Blocks)
            {
                if (this.blocks == TemplateLimits.Blocks + 1)
                {
                    this.Report(line.Number, $"a page can show {TemplateLimits.Blocks} blocks");
                }

                return;
            }

            this.Run(line, scope, depth, to);
        }
    }

    private void Run(Line line, Scope scope, int depth, List<Block> to)
    {
        var number = line.Number;
        switch (line)
        {
            case TextLine l:
                var text = this.Words(l.Text, scope, number);
                to.Add(l.Note ? new NoteBlock(text) : new TextBlock(text));
                break;
            case LinkLine l:
                this.Link(l, scope, to);
                break;
            case BarLine l:
                this.Bar(l, scope, to);
                break;
            case PairsLine l:
                var items = l.Pairs.Select(p => new LabelledValue(this.Words(p.Label, scope, p.Number), this.Words(p.Value, scope, p.Number))).ToList();
                to.Add(l.Figures ? new FiguresBlock(items) : new FactsBlock(items));
                break;
            case TableLine l:
                this.Table(l, scope, to);
                break;
            case SectionLine l:
                var inner = new List<Block>();
                var title = this.Words(l.Title, scope, number);
                this.Run(l.Body, scope, depth, inner);
                to.Add(new SectionBlock(title, inner));
                break;
            case WhenLine l:
                this.Run(this.Holds(l.If, scope, number) ? l.Body : l.Otherwise, scope, depth, to);
                break;
            case EachLine l:
                if (this.List(l.List, scope, number) is { } list)
                {
                    foreach (var item in list.Take(TemplateLimits.Rows))
                    {
                        this.Run(l.Body, Row(item, scope), depth, to);
                    }

                    if (list.Count > TemplateLimits.Rows)
                    {
                        to.Add(new TextBlock($"And {list.Count - TemplateLimits.Rows} more."));
                    }
                }

                break;
            case UseLine l:
                this.Use(l, scope, depth, to);
                break;
        }
    }

    private void Link(LinkLine line, Scope scope, List<Block> to)
    {
        var address = this.Words(line.To, scope, line.Number);
        var good = address.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            && !address.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '"' or '\'' or '<' or '>')
            && Uri.TryCreate(address, UriKind.Absolute, out _);
        if (!good)
        {
            this.Report(line.Number, "a link has to start with https://");
        }

        var text = this.Words(line.Text, scope, line.Number);
        to.Add(good ? new LinkBlock(text, new Uri(address)) : new TextBlock(text));
    }

    private void Bar(BarLine line, Scope scope, List<Block> to)
    {
        var part = this.Calculate(line.Part, scope, line.Number);
        var whole = this.Calculate(line.Whole, scope, line.Number);
        if (ReferenceEquals(part, Unusable) || ReferenceEquals(whole, Unusable))
        {
            return;
        }

        try
        {
            var all = TemplateFormats.Number(whole);
            var share = all > 0 ? TemplateFormats.Number(part) / all : throw new TemplateException("the whole has to be more than 0");
            to.Add(new BarBlock(this.Words(line.Label, scope, line.Number), share, TemplateFormats.Percent(share)));
        }
        catch (Exception e) when (e is TemplateException or OverflowException)
        {
            this.Report(line.Number, e is OverflowException ? "the result is too large" : e.Message);
        }
    }

    private void Table(TableLine line, Scope scope, List<Block> to)
    {
        if (this.List(line.List, scope, line.Number) is not { } list)
        {
            return;
        }

        var shown = Math.Min(line.First ?? TemplateLimits.Rows, TemplateLimits.Rows);
        if (list.Count == 0 || shown == 0)
        {
            to.Add(new TextBlock("Nothing to show."));
            return;
        }

        var headings = line.Columns.Select(c => this.Words(c.Label, scope, c.Number)).ToList();
        var rows = new List<IReadOnlyList<string>>();
        foreach (var item in list.Take(shown).TakeWhile(_ => !this.Full))
        {
            var row = Row(item, scope);
            rows.Add(line.Columns.Select(c => this.Words(c.Value, row, c.Number)).ToList());
        }

        to.Add(new TableBlock(headings, rows, Math.Max(0, list.Count - shown)));
    }

    private void Use(UseLine line, Scope scope, int depth, List<Block> to)
    {
        if (!this.parts.TryGetValue(line.Part, out var part))
        {
            this.Report(line.Number, $"there is no part “{line.Part}”");
            return;
        }

        if (depth >= TemplateLimits.Depth)
        {
            this.Report(line.Number, $"parts can be {TemplateLimits.Depth} deep");
            return;
        }

        // Only what it is given, so that changing a part can't show something it wasn't meant to see.
        var given = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in line.Given)
        {
            var result = this.Calculate(value, scope, line.Number);
            if (!ReferenceEquals(result, Unusable))
            {
                given[name] = result;
            }
        }

        var before = this.problems.Count;
        this.Run(part.Body, new Scope(given, null), depth + 1, to);

        // The author sees a line of this template, not one of the part.
        var inside = part.Problems.Select(p => $"line {p.Line}: {p.Text}").Concat(this.problems.Skip(before).Select(p => p.Text)).ToList();
        this.problems.RemoveRange(before, this.problems.Count - before);
        foreach (var text in inside)
        {
            this.Report(line.Number, text.StartsWith("in the part “", StringComparison.Ordinal) ? text : $"in the part “{line.Part}”: {text}");
        }
    }

    private sealed record Scope(IReadOnlyDictionary<string, object?> Values, Scope? Outer);
}
