// <copyright file="PlainText.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Templates;

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

/// <summary>Writes a page as plain text, for e-mails and exports.</summary>
public static class PlainText
{
    /// <summary>Writes the blocks of a page.</summary>
    /// <param name="page">The page.</param>
    /// <returns>The text, with <c>\n</c> between lines.</returns>
    public static string Write(RenderedPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        var text = new StringBuilder();
        Write(text, page.Blocks);
        return text.ToString().Trim();
    }

    private static void Write(StringBuilder text, IReadOnlyList<Block> blocks)
    {
        foreach (var block in blocks)
        {
            switch (block)
            {
                case TextBlock b:
                    text.Append(b.Text).Append("\n\n");
                    break;
                case NoteBlock b:
                    text.Append("Please note: ").Append(b.Text).Append("\n\n");
                    break;
                case LinkBlock b:
                    text.Append(b.Text).Append(": ").Append(b.To.OriginalString).Append("\n\n");
                    break;
                case BarBlock b:
                    text.Append(b.Label).Append(": ").Append(b.ShareText).Append("\n\n");
                    break;
                case FiguresBlock b:
                    Write(text, b.Items);
                    break;
                case FactsBlock b:
                    Write(text, b.Items);
                    break;
                case TableBlock b:
                    foreach (var row in b.Rows)
                    {
                        text.Append("- ").AppendJoin(", ", row.Select((value, i) => $"{b.Headings[i]}: {value}")).Append('\n');
                    }

                    if (b.More > 0)
                    {
                        text.Append(CultureInfo.InvariantCulture, $"- and {b.More} more\n");
                    }

                    text.Append('\n');
                    break;
                case SectionBlock b:
                    text.Append(b.Title).Append('\n');
                    Write(text, b.Blocks);
                    break;
            }
        }
    }

    private static void Write(StringBuilder text, IReadOnlyList<LabelledValue> items)
    {
        foreach (var item in items)
        {
            text.Append(item.Label).Append(": ").Append(item.Value).Append('\n');
        }

        text.Append('\n');
    }
}
