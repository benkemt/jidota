using System.Text;
using System.Text.RegularExpressions;

namespace Jidota.Spec;

/// <summary>
/// <c>to_text</c> of <c>fetch_source.py</c>: Azure DevOps rich-text fields are HTML; keep the words and the line breaks
/// (ticket 36). The same <c>source.md</c> needs the same text (Invariant 12), so this is a port of what the script
/// runs: <c>html.parser.HTMLParser</c> of Python 3.14 fed once and never closed (<c>convert_charrefs</c> on), a line break
/// before each block tag and <c>- </c> before each list item, then <c>html.unescape</c> over the whole text a second
/// time, no-break spaces made spaces, trailing spaces removed, three line breaks or more made two.
/// </summary>
/// <remarks>
/// Kept from the parser because the script has it too: text after the last tag is dropped when an <c>&amp;</c> in its last
/// 34 characters is followed by no space, tab, line break or <c>;</c> (the parser waits for the rest of a reference
/// that never comes, since the script does not call <c>close()</c>), and so is an unfinished tag, comment or
/// declaration at the end.
/// </remarks>
internal static partial class HtmlText
{
    /// <summary>
    /// What the script's <c>HTMLParser</c> subclass does on a tag: <c>handle_starttag</c> and <c>handle_endtag</c>, writing to
    /// the text. A self-closing tag (<c>&lt;br/&gt;</c>) is <c>handle_startendtag</c>, which calls both.
    /// </summary>
    internal interface ITagHandler
    {
        void Start(string tag, StringBuilder text);

        void End(string tag, StringBuilder text);
    }

    /// <summary><c>_Text</c> of <c>fetch_source.py</c>: a line break before each block tag, <c>- </c> before each list item.</summary>
    private sealed class FetchTags : ITagHandler
    {
        private static readonly HashSet<string> Breaks = ["br", "p", "div", "li", "tr", "h1", "h2", "h3", "h4", "h5", "h6"];

        public void Start(string tag, StringBuilder text)
        {
            if (Breaks.Contains(tag))
                text.Append('\n');
            if (tag == "li")
                text.Append("- ");
        }

        public void End(string tag, StringBuilder text)
        {
        }
    }

    // HTMLParser.CDATA_CONTENT_ELEMENTS (raw text) and RCDATA_CONTENT_ELEMENTS (text with references), plus plaintext.
    private static readonly HashSet<string> RawText = ["script", "style", "xmp", "iframe", "noembed", "noframes", "plaintext"];
    private static readonly HashSet<string> EscapableRawText = ["textarea", "title"];

    // The patterns of html/parser.py, anchored where the parser calls match().
    [GeneratedRegex("""\G[a-zA-Z][^\t\n\r\f />]*[\t\n\r\f /]*(?:(?<=['"\t\n\r\f /])[^\t\n\r\f />][^\t\n\r\f /=>]*(?:[\t\n\r\f ]*=[\t\n\r\f ]*(?:'[^']*'|"[^"]*"|(?!['"])[^>\t\n\r\f ]*))?[\t\n\r\f /]*)*>?""")]
    private static partial Regex LocateTagEnd();

    [GeneratedRegex("""\G([a-zA-Z][^\t\n\r\f />]*)(?:[\t\n\r\f ]|/(?!>))*""")]
    private static partial Regex TagFind();

    [GeneratedRegex("""\G((?<=['"\t\n\r\f /])[^\t\n\r\f />][^\t\n\r\f /=>]*)([\t\n\r\f ]*=[\t\n\r\f ]*('[^']*'|"[^"]*"|(?!['"])[^>\t\n\r\f ]*))?(?:[\t\n\r\f ]|/(?!>))*""")]
    private static partial Regex AttributeFind();

    [GeneratedRegex("--!?>")]
    private static partial Regex CommentClose();

    [GeneratedRegex(@"\G-?>")]
    private static partial Regex CommentAbruptClose();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ManyBreaks();

    /// <summary><c>to_text(value)</c> for a value that is a string; an empty one gives an empty text.</summary>
    public static string ToText(string html) => ToText(html, new FetchTags());

    /// <summary>
    /// <c>to_text</c> with the tag handling of another script's parser (<paramref name="tags"/>, one instance per text: it may
    /// keep state), and the same text afterwards: <c>html.unescape</c>, no-break spaces made spaces, trailing spaces removed,
    /// three line breaks or more made two, stripped.
    /// </summary>
    public static string ToText(string html, ITagHandler tags)
    {
        if (html.Length == 0)
            return "";
        var text = PyText.Unescape(new Parser(html, tags).Run()).Replace('\u00A0', ' ');
        var lines = PyText.SplitLines(text).Select(PyText.RStrip);
        return PyText.Strip(ManyBreaks().Replace(string.Join("\n", lines), "\n\n"));
    }

    private static bool IsAsciiLetter(string raw, int i) => i < raw.Length && char.IsAsciiLetter(raw[i]);

    // HTMLParser.goahead(end=False) with convert_charrefs=True, and the parse_* methods it calls; handle_starttag and
    // handle_endtag are those of the tag handler, handle_data appends, every other handler does nothing.
    private sealed class Parser(string raw, ITagHandler tags)
    {
        private readonly StringBuilder _out = new();
        private string? _rawTextElement;
        private Regex? _rawTextEnd;
        private bool _escapable = true;

        public string Run()
        {
            var n = raw.Length;
            var i = 0;
            while (i < n)
            {
                int j;
                if (_rawTextElement is null)
                {
                    j = raw.IndexOf('<', i);
                    if (j < 0)
                    {
                        var from = Math.Max(i, n - 34);
                        var amp = raw.LastIndexOf('&', n - 1, n - from);
                        if (amp >= 0 && raw.IndexOfAny(['\t', '\n', '\r', '\f', ' ', ';'], amp) < 0)
                            break; // waits for the rest of a reference
                        j = n;
                    }
                }
                else
                {
                    var end = _rawTextEnd!.Match(raw, i);
                    if (!end.Success)
                        break;
                    j = end.Index;
                }

                if (i < j)
                    _out.Append(_escapable ? PyText.Unescape(raw[i..j]) : raw[i..j]);
                i = j;
                if (i == n)
                    break;

                // raw[i] is '<': the search above stops at nothing else.
                int k;
                if (IsAsciiLetter(raw, i + 1))
                    k = StartTag(i);
                else if (At(i, "</"))
                    k = EndTag(i);
                else if (At(i, "<!--"))
                    k = Comment(i);
                else if (At(i, "<?"))
                    k = UpTo('>', i + 2);
                else if (At(i, "<!"))
                    k = Declaration(i);
                else if (i + 1 < n)
                {
                    _out.Append('<');
                    k = i + 1;
                }
                else
                    break;
                if (k < 0)
                    break; // unfinished at the end: never closed, so never given
                i = k;
            }
            return _out.ToString();
        }

        private bool At(int i, string prefix) => raw.AsSpan(i).StartsWith(prefix, StringComparison.Ordinal);

        private int UpTo(char c, int from)
        {
            var at = raw.IndexOf(c, from);
            return at < 0 ? -1 : at + 1;
        }

        private int StartTag(int i)
        {
            var located = LocateTagEnd().Match(raw, i + 1);
            var endPosition = located.Index + located.Length;
            if (raw[endPosition - 1] != '>')
                return -1;

            var name = TagFind().Match(raw, i + 1);
            var tag = name.Groups[1].Value.ToLowerInvariant();
            var k = name.Index + name.Length;
            while (k < endPosition)
            {
                var attribute = AttributeFind().Match(raw, k);
                if (!attribute.Success)
                    break;
                k = attribute.Index + attribute.Length;
            }

            var close = PyText.Strip(raw[k..endPosition]);
            if (close is not (">" or "/>"))
            {
                _out.Append(raw[i..endPosition]);
                return endPosition;
            }
            tags.Start(tag, _out);
            // <tag/> is handle_startendtag, which calls handle_starttag then handle_endtag and leaves the content mode alone.
            if (close.EndsWith("/>", StringComparison.Ordinal))
                tags.End(tag, _out);
            else
            {
                if (RawText.Contains(tag))
                    SetRawText(tag, escapable: false);
                else if (EscapableRawText.Contains(tag))
                    SetRawText(tag, escapable: true);
            }
            return endPosition;
        }

        private void SetRawText(string tag, bool escapable)
        {
            _rawTextElement = tag;
            _escapable = escapable;
            // re.IGNORECASE | re.ASCII: each letter both ways, nothing else (.NET's ignore-case would take more).
            var pattern = new StringBuilder("</");
            foreach (var c in tag)
                pattern.Append('[').Append(char.ToLowerInvariant(c)).Append(char.ToUpperInvariant(c)).Append(']');
            _rawTextEnd = tag == "plaintext" ? new Regex(@"\z") : new Regex(pattern + @"(?=[\t\n\r\f />])", RegexOptions.CultureInvariant);
        }

        private int EndTag(int i)
        {
            if (raw.IndexOf('>', i + 2) < 0)
                return -1;
            if (!IsAsciiLetter(raw, i + 2))
                return i + 2 < raw.Length && raw[i + 2] == '>' ? i + 3 : UpTo('>', i + 2);

            var located = LocateTagEnd().Match(raw, i + 2);
            var endPosition = located.Index + located.Length;
            if (raw[endPosition - 1] != '>')
                return -1;
            // The name of parse_endtag: tagfind_tolerant from the letter after "</", lower-cased.
            tags.End(TagFind().Match(raw, i + 2).Groups[1].Value.ToLowerInvariant(), _out);
            _rawTextElement = null;
            _rawTextEnd = null;
            _escapable = true;
            return endPosition;
        }

        private int Comment(int i)
        {
            var close = CommentClose().Match(raw, i + 4);
            if (!close.Success)
                close = CommentAbruptClose().Match(raw, i + 4);
            return close.Success ? close.Index + close.Length : -1;
        }

        private int Declaration(int i)
        {
            if (At(i, "<![CDATA["))
            {
                var end = raw.IndexOf("]]>", i + 9, StringComparison.Ordinal);
                return end < 0 ? -1 : end + 3;
            }
            if (raw.Length >= i + 9 && raw.AsSpan(i, 9).Equals("<!doctype", StringComparison.OrdinalIgnoreCase))
                return UpTo('>', i + 9);
            return UpTo('>', i + 2);
        }
    }
}
