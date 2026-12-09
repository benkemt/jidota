using System.Text;
using System.Text.RegularExpressions;
using Jidota.Spec;

namespace Jidota.WorkItems;

/// <summary>
/// The text rules of <c>workitems.py</c> (ticket 40): <c>to_text</c> of an HTML description, and the patterns that find
/// numbering in a title, pointers to the document, finding identifiers, banned words and <c>file:line</c> references.
/// </summary>
/// <remarks>
/// The patterns are Python's <c>re</c> on <c>str</c>, written out where .NET reads the same escape another way: Python's
/// <c>\w</c> is a letter, a number or <c>_</c> (<c>str.isalnum</c>), where .NET's takes combining marks and connector
/// punctuation too and leaves out letter-like numbers; <c>\b</c> is the edge of that <c>\w</c>; <c>\s</c> is
/// <c>str.isspace</c>, which also takes U+001C to U+001F. <c>\d</c> is the decimal digits in both.
/// </remarks>
internal static partial class PlanText
{
    private const string B = @"(?:(?<=[\p{L}\p{N}_])(?![\p{L}\p{N}_])|(?<![\p{L}\p{N}_])(?=[\p{L}\p{N}_]))";
    private const string S = @"[\s\x1c-\x1f]";
    private const RegexOptions Plain = RegexOptions.CultureInvariant;
    private const RegexOptions NoCase = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    /// <summary><c>KEY</c>.</summary>
    public static readonly Regex Key = new(@"^[A-Za-z0-9_-]+$", Plain);

    /// <summary><c>FINDING_ID</c>: an identifier such as <c>TT-02</c>.</summary>
    public static readonly Regex FindingId = new($@"{B}[A-Z]{{1,6}}-\d+{B}", Plain);

    /// <summary><c>NUMBERING</c>: what makes a title carry a number or an identifier.</summary>
    public static readonly Regex[] Numbering =
    [
        new($@"^{S}*(\d+(\.\d+)*[.)]?|[A-Za-z][.)]){S}", Plain),
        new($@"^{S}*\[", Plain),
        new($@"{B}(US|PBI|E|F|T){S}?\d+(\.\d+)*{B}", Plain),
        new($@"{B}(epic|feature|story|task|item|step|phase){S}*#?\d+{B}", NoCase),
        FindingId,
    ];

    /// <summary><c>NOT_AN_ID</c>: standard names that look like an identifier.</summary>
    public static readonly Regex NotAnId = new($@"{B}(UTF|SHA|AES|ISO|IEC|RSA|TLS|SSL|IEEE|CVE|CWE)-\d+(-\d+)?{B}", Plain);

    /// <summary><c>DOC_POINTER</c>: <c>section 12</c>, <c>§3.1</c>…</summary>
    public static readonly Regex DocPointer = new($@"(?:{B}(?:section|chapter|appendix|finding)s?|§){S}*\d+(?:\.\d+)*", NoCase);

    /// <summary><c>CODE</c>: a <c>&lt;pre&gt;</c> or <c>&lt;code&gt;</c> element.</summary>
    public static readonly Regex Code = new($@"<(pre|code){B}[^>]*>.*?</\1>", NoCase | RegexOptions.Singleline);

    /// <summary>The start of a <c>&lt;pre&gt;</c> or <c>&lt;code&gt;</c> element in an epic or feature description.</summary>
    public static readonly Regex CodeStart = new($@"<(pre|code){B}", NoCase);

    public static readonly Regex ListItem = new($@"<li{B}", NoCase);

    public static readonly Regex OrderedList = new($@"<ol{B}", NoCase);

    /// <summary><c>STORY_VERBS_ERROR</c>, <c>STORY_VERBS_WARN</c>.</summary>
    public static readonly HashSet<string> StoryVerbsError = ["add", "fix", "implement"];

    public static readonly HashSet<string> StoryVerbsWarn =
    [
        "create", "update", "remove", "refactor", "log", "make", "use", "replace", "move", "rename", "introduce", "handle", "migrate",
        "delete", "write", "change", "set", "enable", "disable",
    ];

    /// <summary><c>AC_BANNED</c>.</summary>
    public static readonly Regex AcBanned = new($@"{B}(should|properly|correctly|as expected|if needed){B}", NoCase);

    /// <summary><c>FILE_REF</c>: <c>path/file.ext:12</c> or <c>file.ext:12-18</c>.</summary>
    public static readonly Regex FileRef = new(
        $@"(?<![\p{{L}}\p{{N}}_/\\.-])((?:[\p{{L}}\p{{N}}_.-]+[/\\])*[\p{{L}}\p{{N}}_-][\p{{L}}\p{{N}}_.-]*\.[A-Za-z][A-Za-z0-9]{{0,5}}):(\d+)(?:{S}*-{S}*(\d+))?",
        Plain);

    /// <summary><c>PRE</c>: the content of each <c>&lt;pre&gt;</c> block.</summary>
    public static readonly Regex Pre = new(@"<pre[^>]*>(.*?)</pre>", NoCase | RegexOptions.Singleline);

    /// <summary><c>TAG</c>.</summary>
    public static readonly Regex Tag = new(@"<[^>]+>", Plain);

    private static readonly Regex Spaces = new($"{S}+", Plain);

    /// <summary><c>norm</c>: runs of white space made one space, stripped.</summary>
    public static string Norm(string text) => PyText.Strip(Spaces.Replace(text, " "));

    /// <summary><c>numbered(title)</c>: a number or an identifier once the standard names are taken out.</summary>
    public static bool IsNumbered(string title)
    {
        var cleaned = NotAnId.Replace(title, "");
        return Numbering.Any(rx => rx.IsMatch(cleaned));
    }

    /// <summary>
    /// <c>to_text</c>: descriptions are HTML; keep the words and the line breaks. The parser of <c>fetch_source.py</c>
    /// (<see cref="HtmlText"/>) with the tags of this script's <c>_Text</c>.
    /// </summary>
    public static string ToText(string? html) => string.IsNullOrEmpty(html) ? "" : HtmlText.ToText(html, new Tags());

    /// <summary>
    /// <c>_Text</c> of <c>workitems.py</c>: a blank line before <c>p</c>, <c>pre</c>, <c>ol</c>, <c>ul</c>, a line break
    /// before the other block tags, <c>1. </c>, <c>2. </c>… before an item of a numbered list and <c>- </c> before any other;
    /// a line break after <c>&lt;/pre&gt;</c>.
    /// </summary>
    private sealed class Tags : HtmlText.ITagHandler
    {
        private static readonly HashSet<string> Breaks = ["br", "p", "div", "li", "tr", "pre", "h1", "h2", "h3", "h4", "h5", "h6"];

        private readonly List<int> _lists = [];

        public void Start(string tag, StringBuilder text)
        {
            if (tag is "p" or "pre" or "ol" or "ul")
                text.Append("\n\n");
            else if (Breaks.Contains(tag))
                text.Append('\n');
            if (tag == "ol")
                _lists.Add(0);
            else if (tag == "ul")
                _lists.Add(-1);
            else if (tag == "li")
            {
                if (_lists.Count > 0 && _lists[^1] >= 0)
                    text.Append(++_lists[^1]).Append(". ");
                else
                    text.Append("- ");
            }
        }

        public void End(string tag, StringBuilder text)
        {
            if (tag is "ol" or "ul" && _lists.Count > 0)
                _lists.RemoveAt(_lists.Count - 1);
            if (tag == "pre")
                text.Append('\n');
        }
    }

    /// <summary><c>html.escape(text)</c>: <c>&amp;</c>, <c>&lt;</c>, <c>&gt;</c>, <c>"</c> and <c>'</c>.</summary>
    public static string Escape(string text) => text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal).Replace("'", "&#x27;", StringComparison.Ordinal);
}
