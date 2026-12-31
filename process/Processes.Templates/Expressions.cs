// <copyright file="Expressions.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Templates;

using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

/// <summary>A mistake of the author. <see cref="Line"/> is 0 when only the caller knows it.</summary>
internal sealed class TemplateException(string message, int line = 0) : Exception(message)
{
    public int Line { get; } = line;
}

/// <summary>Plain text, or a value to fill in.</summary>
internal sealed record Piece(string? Text, Value? Value);

/// <summary>A constant, or the path of a value.</summary>
internal sealed record Operand(object? Constant, string? Path);

/// <summary>A value and the ways to show it, in order.</summary>
internal sealed record Value(Operand Of, IReadOnlyList<Format> Formats);

internal sealed record Format(string Name, IReadOnlyList<Operand> Arguments);

internal abstract record Condition;

internal sealed record Not(Condition Inner) : Condition;

internal sealed record AllOf(IReadOnlyList<Condition> Inner) : Condition;

internal sealed record AnyOf(IReadOnlyList<Condition> Inner) : Condition;

internal sealed record Has(Operand Of) : Condition;

internal sealed record Compare(Value Left, string? Operator, Value? Right) : Condition;

/// <summary>Reads what is inside <c>{{…}}</c> and after <c>when</c>.</summary>
internal sealed partial class Expressions
{
    private readonly List<Token> tokens;
    private int at;
    private int deep;

    private Expressions(string text) => this.tokens = Split(text);

    private Token? Next => this.at < this.tokens.Count ? this.tokens[this.at] : null;

    /// <summary>Reads text with <c>{{…}}</c> in it.</summary>
    public static IReadOnlyList<Piece> Mixed(string text)
    {
        var pieces = new List<Piece>();
        var at = 0;
        for (int from; (from = text.IndexOf("{{", at, StringComparison.Ordinal)) >= 0;)
        {
            var to = text.IndexOf("}}", from, StringComparison.Ordinal);
            if (to < 0)
            {
                throw new TemplateException("a “}}” is missing");
            }

            if (from > at)
            {
                pieces.Add(new Piece(text[at..from], null));
            }

            pieces.Add(new Piece(null, Value(text[(from + 2)..to])));
            at = to + 2;
        }

        if (at < text.Length)
        {
            pieces.Add(new Piece(text[at..], null));
        }

        return pieces;
    }

    public static Value Value(string text) => new Expressions(text).Whole(e => e.ReadValue());

    public static Condition Condition(string text) => new Expressions(text).Whole(e => e.ReadAny());

    private static List<Token> Split(string text)
    {
        var tokens = new List<Token>();
        var end = text.TrimEnd().Length;
        for (var at = 0; at < end;)
        {
            var match = TokenPattern().Match(text, at);
            if (!match.Success)
            {
                throw new TemplateException($"I don’t understand “{text[at..].Trim()}”");
            }

            at = match.Index + match.Length;
            tokens.Add(
                match.Groups["text"] is { Success: true } s ? new Token(s.Value, null, null)
                : match.Groups["number"] is { Success: true } n ? new Token(ToNumber(n.Value), null, null)
                : match.Groups["sign"] is { Success: true } o ? new Token(null, o.Value, null)
                : new Token(null, null, match.Groups["path"].Value));
        }

        return tokens;
    }

    private static object ToNumber(string text) => TemplateFormats.TryNumber(text, out var number) ? number : throw new TemplateException($"“{text}” is too large");

    private T Whole<T>(Func<Expressions, T> read)
    {
        var result = read(this);
        return this.Next is { } rest ? throw new TemplateException($"I don’t understand “{rest}” here") : result;
    }

    private bool Take(string word)
    {
        if (this.Next?.Path != word)
        {
            return false;
        }

        this.at++;
        return true;
    }

    private Operand ReadOperand()
    {
        if (this.Next is not { } token)
        {
            throw new TemplateException("a value is missing");
        }

        this.at++;
        return token.Sign is null ? new Operand(token.Constant, token.Path) : throw new TemplateException($"a value is missing before “{token.Sign}”");
    }

    private Value ReadValue()
    {
        var of = this.ReadOperand();
        var formats = new List<Format>();
        while (this.Next?.Sign == "|")
        {
            this.at++;
            var name = this.Next?.Path;
            this.at++;
            if (name is null || !TemplateFormats.Known.TryGetValue(name, out var format))
            {
                throw new TemplateException($"there is no format “{name ?? "?"}”. There are: {string.Join(", ", TemplateFormats.Known.Keys)}");
            }

            var arguments = new List<Operand>();
            while (this.Next is { Sign: null, Path: not ("and" or "or") })
            {
                arguments.Add(this.ReadOperand());
            }

            if (arguments.Count < format.Fewest || arguments.Count > format.Most)
            {
                var count = format.Fewest == format.Most ? $"{format.Fewest}" : $"{format.Fewest} to {format.Most}";
                throw new TemplateException($"“{name}” needs {count} value{(format.Most == 1 ? string.Empty : "s")} after it");
            }

            formats.Add(new Format(name, arguments));
        }

        return new Value(of, formats);
    }

    private Condition ReadAny()
    {
        var all = new List<Condition> { this.ReadAll() };
        while (this.Take("or"))
        {
            all.Add(this.ReadAll());
        }

        return all.Count == 1 ? all[0] : new AnyOf(all);
    }

    private Condition ReadAll()
    {
        var all = new List<Condition> { this.ReadOne() };
        while (this.Take("and"))
        {
            all.Add(this.ReadOne());
        }

        return all.Count == 1 ? all[0] : new AllOf(all);
    }

    // Counts how deep it is: running out of stack would end the process.
    private Condition ReadOne()
    {
        if (++this.deep > TemplateLimits.Nesting)
        {
            throw new TemplateException("this condition is nested too deeply");
        }

        var result = this.ReadSingle();
        this.deep--;
        return result;
    }

    private Condition ReadSingle()
    {
        if (this.Take("not"))
        {
            return new Not(this.ReadOne());
        }

        if (this.Take("has"))
        {
            return new Has(this.ReadOperand());
        }

        if (this.Next?.Sign == "(")
        {
            this.at++;
            var inner = this.ReadAny();
            var closed = this.Next?.Sign == ")";
            this.at++;
            return closed ? inner : throw new TemplateException("a “)” is missing");
        }

        var left = this.ReadValue();
        if (this.Next?.Sign is not { } sign || sign == ")")
        {
            return new Compare(left, null, null);
        }

        this.at++;
        return sign == "(" ? throw new TemplateException("I don’t understand “(” here") : new Compare(left, sign, this.ReadValue());
    }

    [GeneratedRegex(@"\G\s*(?:'(?<text>[^']*)'|(?<number>-?[0-9]+(?:\.[0-9]+)?)(?![A-Za-z0-9_.])|(?<sign>>=|<=|!=|=|>|<|\||\(|\))|(?<path>[A-Za-z_][A-Za-z0-9_-]*(?:\.[A-Za-z0-9_-]+)*))", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    private sealed record Token(object? Constant, string? Sign, string? Path)
    {
        public override string ToString() => this.Sign ?? this.Path ?? Convert.ToString(this.Constant, CultureInfo.InvariantCulture)!;
    }
}
