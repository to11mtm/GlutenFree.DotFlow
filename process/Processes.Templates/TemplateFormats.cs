// <copyright file="TemplateFormats.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Templates;

using System.Collections.Generic;
using System.Globalization;
using System.Linq;

/// <summary>The ways to show a value. The browser's engine has the same ones.</summary>
internal static class TemplateFormats
{
    private const string Minus = "−";

    public static readonly IReadOnlyDictionary<string, FormatKind> Known = new Dictionary<string, FormatKind>
    {
        ["number"] = new(0, 1, (v, a) => a.Count == 0 ? Grouped(Number(v), 0, 6) : Grouped(Number(v), Digits(a[0]), Digits(a[0]))),
        ["money"] = new(0, 1, (v, a) => Money(Number(v), a.Count == 0 ? "€" : Show(a[0]))),
        ["percent"] = new(0, 0, (v, _) => Percent(Number(v))),
        ["days"] = new(0, 0, (v, _) => Days(Number(v))),
        ["plus"] = new(1, 1, (v, a) => Calculate(Number(v), Number(a[0]), decimal.Add)),
        ["minus"] = new(1, 1, (v, a) => Calculate(Number(v), Number(a[0]), decimal.Subtract)),
        ["times"] = new(1, 1, (v, a) => Calculate(Number(v), Number(a[0]), decimal.Multiply)),
        ["count"] = new(0, 0, (v, _) => v is List<object?> l ? (decimal)l.Count : throw new TemplateException("only a list can be counted")),
        ["join"] = new(0, 1, (v, a) => v is List<object?> l ? string.Join(a.Count == 0 ? ", " : Show(a[0]), l.Select(Show)) : throw new TemplateException("only a list can be joined")),
        ["plural"] = new(2, 2, (v, a) => $"{Grouped(Number(v), 0, 6)} {Show(Number(v) == 1 ? a[0] : a[1])}"),

        // The renderer does this one: it is about values that are missing.
        ["default"] = new(1, 1, (v, _) => v),
    };

    public static string Show(object? value) => value switch
    {
        null => string.Empty,
        true => "yes",
        false => "no",
        string s => s,
        decimal d => d.ToString("0.############################", CultureInfo.InvariantCulture),
        List<object?> l => string.Join(", ", l.Select(Show)),
        _ => throw new TemplateException("a group can’t be shown as text, choose one of its values"),
    };

    public static decimal Number(object? value)
        => value is decimal d ? d : value is string s && TryNumber(s.Trim(), out var n) ? n : throw new TemplateException($"“{Show(value)}” is not a number");

    // Only digits with a point: no exponent, no separators, nothing that depends on a language.
    public static bool TryNumber(string text, out decimal number)
        => decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out number)
            && char.IsAsciiDigit(text[^1]) && (char.IsAsciiDigit(text[0]) || (text[0] == '-' && char.IsAsciiDigit(text[1])));

    public static string Percent(decimal share) => Grouped(Calculate(share, 100, decimal.Multiply), 0, 1) + "%";

    private static string Money(decimal value, string currency)
    {
        var digits = decimal.IsInteger(value) ? 0 : 2;
        var text = Grouped(value, digits, digits);
        return text.StartsWith(Minus, StringComparison.Ordinal) ? Minus + currency + text[1..] : currency + text;
    }

    private static string Grouped(decimal value, int fewest, int most)
    {
        var rounded = decimal.Round(value, most, MidpointRounding.AwayFromZero);
        var text = Math.Abs(rounded).ToString("#,0." + new string('0', fewest) + new string('#', most - fewest), CultureInfo.InvariantCulture);
        return rounded < 0 ? Minus + text : text;
    }

    private static int Digits(object? value)
        => Number(value) is var n && decimal.IsInteger(n) && n is >= 0 and <= 6 ? (int)n : throw new TemplateException("use 0 to 6 decimals");

    private static string Days(decimal days)
    {
        if (!decimal.IsInteger(days))
        {
            throw new TemplateException("a number of days has to be whole");
        }

        return days switch
        {
            > 1 => $"in {Show(days)} days",
            1 => "tomorrow",
            0 => "today",
            -1 => "yesterday",
            _ => $"{Show(-days)} days ago",
        };
    }

    private static decimal Calculate(decimal a, decimal b, Func<decimal, decimal, decimal> how)
    {
        try
        {
            return decimal.Round(how(a, b), 6, MidpointRounding.AwayFromZero);
        }
        catch (OverflowException)
        {
            throw new TemplateException("the result is too large");
        }
    }

    /// <summary>A format.</summary>
    /// <param name="Fewest">The fewest values after its name.</param>
    /// <param name="Most">The most.</param>
    /// <param name="Apply">What it does.</param>
    internal sealed record FormatKind(int Fewest, int Most, Func<object?, IReadOnlyList<object?>, object?> Apply);
}
