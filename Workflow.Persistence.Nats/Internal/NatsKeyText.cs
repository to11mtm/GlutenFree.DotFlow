// <copyright file="NatsKeyText.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Nats.Internal;

using System.Globalization;
using System.Text;

/// <summary>
/// Puts any text into a NATS key, which only takes ASCII letters, digits and <c>- / _ = .</c>. Other characters become
/// <c>=</c> and two hexadecimal digits per UTF-8 byte. A text that is fine as it is stays the same, so keys from before this are found.
/// </summary>
internal static class NatsKeyText
{
    /// <summary>Turns a text into a part of a key.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The part. Different texts give different parts.</returns>
    public static string Encode(string text)
    {
        var key = new StringBuilder(text.Length);
        var bytes = Encoding.UTF8.GetBytes(text);
        for (var i = 0; i < bytes.Length; i++)
        {
            var c = (char)bytes[i];
            var asIs = c switch
            {
                '-' or '/' or '_' => true,
                '.' => i > 0 && i < bytes.Length - 1 && bytes[i - 1] != '.', // no part of a subject may be empty
                '=' => !IsEscape(bytes, i),
                _ => char.IsAsciiLetterOrDigit(c),
            };
            if (asIs)
            {
                key.Append(c);
            }
            else
            {
                key.Append('=').Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return key.ToString();
    }

    /// <summary>Turns a part of a key back into the text.</summary>
    /// <param name="part">What <see cref="Encode"/> gave.</param>
    /// <returns>The text.</returns>
    public static string Decode(string part)
    {
        var from = Encoding.UTF8.GetBytes(part);
        var to = new List<byte>(from.Length);
        for (var i = 0; i < from.Length; i++)
        {
            if (from[i] == '=' && IsEscape(from, i))
            {
                to.Add(Convert.ToByte(part.Substring(i + 1, 2), 16));
                i += 2;
            }
            else
            {
                to.Add(from[i]);
            }
        }

        return Encoding.UTF8.GetString(to.ToArray());
    }

    private static bool IsEscape(byte[] text, int at)
        => at + 2 < text.Length && char.IsAsciiHexDigitUpper((char)text[at + 1]) && char.IsAsciiHexDigitUpper((char)text[at + 2]);
}
