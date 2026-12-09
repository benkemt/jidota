namespace Jidota.WorkItems;

/// <summary>
/// The <c>pathlib</c> readings <c>workitems.py</c> makes of the document argument (ticket 40): <c>Path(document).as_posix()</c>
/// in <c>target.json</c>, <c>.stem</c> for the work folder, <c>.name</c> for the check that an item never names its document.
/// On Windows, <c>\</c> and <c>/</c> both separate, as in a <c>WindowsPath</c>; elsewhere only <c>/</c> does.
/// </summary>
internal static class PyPath
{
    private static readonly bool Windows = OperatingSystem.IsWindows();

    private static (string Anchor, List<string> Parts) Split(string path)
    {
        var text = Windows ? path.Replace('\\', '/') : path;
        var anchor = "";
        if (Windows && text.Length >= 2 && text[1] == ':' && char.IsAsciiLetter(text[0]))
        {
            anchor = text[..2];
            text = text[2..];
        }
        if (text.StartsWith('/'))
        {
            // POSIX keeps exactly two leading slashes; a UNC root starts with two on Windows.
            var two = text.StartsWith("//", StringComparison.Ordinal) && (Windows || !text.StartsWith("///", StringComparison.Ordinal));
            anchor += two ? "//" : "/";
        }
        // pathlib drops empty and "." parts; ".." stays.
        return (anchor, [.. text.Split('/').Where(p => p.Length > 0 && p != ".")]);
    }

    /// <summary><c>as_posix()</c>: the anchor, then the parts joined by <c>/</c>; <c>.</c> when there is nothing.</summary>
    public static string AsPosix(string path)
    {
        var (anchor, parts) = Split(path);
        var posix = anchor + string.Join('/', parts);
        return posix.Length > 0 ? posix : ".";
    }

    /// <summary><c>.name</c>: the last part, empty for a bare anchor or <c>.</c>.</summary>
    public static string Name(string path) => Split(path).Parts is { Count: > 0 } parts ? parts[^1] : "";

    /// <summary><c>.stem</c>: the name without its last suffix; a name starting with its only dot, or <c>..</c>, has none.</summary>
    public static string Stem(string path)
    {
        var name = Name(path);
        var dot = name.LastIndexOf('.');
        return dot > 0 && name != ".." ? name[..dot] : name;
    }

    /// <summary><c>as_posix()</c> of a path of this OS: what the script prints for a folder or a file it built.</summary>
    public static string Posix(string path) => Windows ? path.Replace('\\', '/') : path;
}
