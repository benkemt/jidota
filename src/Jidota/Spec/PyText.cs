using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace Jidota.Spec;

/// <summary>
/// The few string rules of Python that <c>fetch_source.py</c> relies on, where .NET differs (ticket 36,
/// Invariant 12): what is whitespace, where a line ends, how a slice counts, how <c>urllib.parse.quote</c>
/// encodes, and the text of <c>html.unescape</c>.
/// </summary>
internal static partial class PyText
{
    /// <summary><c>str.isspace</c>: .NET's white space plus the separators U+001C to U+001F, which Python counts too.</summary>
    public static bool IsSpace(char c) => char.IsWhiteSpace(c) || c is >= '\x1c' and <= '\x1f';

    /// <summary><c>str.strip()</c>.</summary>
    public static string Strip(string text) => RStrip(LStrip(text));

    /// <summary><c>str.rstrip()</c>.</summary>
    public static string RStrip(string text)
    {
        var end = text.Length;
        while (end > 0 && IsSpace(text[end - 1]))
            end--;
        return text[..end];
    }

    private static string LStrip(string text)
    {
        var start = 0;
        while (start < text.Length && IsSpace(text[start]))
            start++;
        return text[start..];
    }

    /// <summary>
    /// <c>str.splitlines()</c>: a line ends at <c>\n</c>, <c>\r</c>, <c>\r\n</c>, <c>\v</c>, <c>\f</c>, U+001C to U+001E,
    /// U+0085, U+2028 or U+2029; a break at the very end gives no empty last line.
    /// </summary>
    public static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is not ('\n' or '\r' or '\v' or '\f' or '\x1c' or '\x1d' or '\x1e' or '\x85' or '\u2028' or '\u2029'))
                continue;
            lines.Add(text[start..i]);
            if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                i++;
            start = i + 1;
        }
        if (start < text.Length)
            lines.Add(text[start..]);
        return lines;
    }

    /// <summary><c>text[:count]</c>: the first <paramref name="count"/> code points, not UTF-16 units.</summary>
    public static string Head(string text, int count)
    {
        var builder = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (count-- == 0)
                break;
            builder.Append(rune.ToString());
        }
        return builder.ToString();
    }

    /// <summary><c>urllib.parse.quote(text)</c>: UTF-8, letters, digits, <c>_.-~</c> and <c>/</c> kept, the rest <c>%XX</c>.</summary>
    public static string Quote(string text)
    {
        var builder = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            if (b is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'0' and <= (byte)'9')
                or (byte)'_' or (byte)'.' or (byte)'-' or (byte)'~' or (byte)'/')
                builder.Append((char)b);
            else
                builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return builder.ToString();
    }

    /// <summary>
    /// <c>int(digits)</c> of a <c>\d+</c> match: any Unicode decimal digit, as Python's <c>\d</c> and <c>int</c> take them,
    /// leading zeros dropped, no upper bound.
    /// </summary>
    public static BigInteger Integer(string digits)
    {
        var value = BigInteger.Zero;
        foreach (var c in digits)
            value = value * 10 + (int)char.GetNumericValue(c);
        return value;
    }

    // --- html.unescape -------------------------------------------------------------------------------------------------

    [GeneratedRegex(@"&(#[0-9]+;?|#[xX][0-9a-fA-F]+;?|[^\t\n\f <&#;]{1,32};?)", RegexOptions.CultureInvariant)]
    private static partial Regex CharRef();

    // _invalid_charrefs of html/__init__.py: the Windows-1252 meaning of 0x80-0x9F, and two more.
    private static readonly Dictionary<int, string> InvalidCharRefs = new()
    {
        [0x00] = "\uFFFD", [0x0d] = "\r", [0x80] = "\u20AC", [0x81] = "\x81", [0x82] = "\u201A", [0x83] = "\u0192",
        [0x84] = "\u201E", [0x85] = "…", [0x86] = "\u2020", [0x87] = "\u2021", [0x88] = "\u02C6", [0x89] = "\u2030",
        [0x8a] = "\u0160", [0x8b] = "\u2039", [0x8c] = "\u0152", [0x8d] = "\x8d", [0x8e] = "\u017D", [0x8f] = "\x8f",
        [0x90] = "\x90", [0x91] = "\u2018", [0x92] = "\u2019", [0x93] = "\u201C", [0x94] = "\u201D", [0x95] = "\u2022",
        [0x96] = "\u2013", [0x97] = "—", [0x98] = "\u02DC", [0x99] = "\u2122", [0x9a] = "\u0161", [0x9b] = "\u203A",
        [0x9c] = "\u0153", [0x9d] = "\x9d", [0x9e] = "\u017E", [0x9f] = "\u0178",
    };

    // _invalid_codepoints of html/__init__.py: a reference to one of them is dropped.
    private static bool IsInvalidCodePoint(int value) =>
        value is >= 0x1 and <= 0x8 or 0xb or >= 0xe and <= 0x1f or >= 0x7f and <= 0x9f or >= 0xfdd0 and <= 0xfdef
        || (value & 0xFFFE) == 0xFFFE;

    /// <summary>
    /// <c>html.unescape</c>: numeric references with or without <c>;</c>, the HTML5 named references
    /// (<see cref="Html5Entities"/>), a legacy name without <c>;</c> matched by its longest prefix.
    /// </summary>
    public static string Unescape(string text) => !text.Contains('&') ? text : CharRef().Replace(text, m => Reference(m.Groups[1].Value));

    private static string Reference(string s)
    {
        if (s[0] == '#')
        {
            var hex = s[1] is 'x' or 'X';
            var digits = (hex ? s[2..] : s[1..]).TrimEnd(';');
            var number = hex ? BigInteger.Parse("0" + digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture)
                : BigInteger.Parse(digits, CultureInfo.InvariantCulture);
            if (number <= 0xff && InvalidCharRefs.TryGetValue((int)number, out var replaced))
                return replaced;
            if (number >= 0xD800 && number <= 0xDFFF || number > 0x10FFFF)
                return "\uFFFD";
            var value = (int)number;
            return IsInvalidCodePoint(value) ? "" : char.ConvertFromUtf32(value);
        }
        if (Html5Entities.Table.TryGetValue(s, out var named))
            return named;
        for (var x = s.Length - 1; x > 1; x--)
        {
            if (Html5Entities.Table.TryGetValue(s[..x], out var prefix))
                return prefix + s[x..];
        }
        return "&" + s;
    }
}
