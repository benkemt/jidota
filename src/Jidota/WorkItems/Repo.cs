using System.Text;
using Jidota.Hosts;
using Jidota.Spec;

namespace Jidota.WorkItems;

/// <summary>
/// <c>Repo</c> of <c>workitems.py</c>: the <c>file:line</c> references of a plan, resolved against the files git tracks in
/// the working copy (ticket 40). Outside a git repository nothing is resolved, and the check says no reference was verified.
/// </summary>
internal sealed class Repo
{
    // decode("utf-8", errors="replace"): an invalid byte sequence becomes U+FFFD, the file is still read.
    private static readonly UTF8Encoding Replacing = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly Dictionary<string, List<string>> _lines = new(StringComparer.Ordinal);

    private Repo(bool ok, string? root, List<string> files) => (Ok, Root, Files) = (ok, root, files);

    public bool Ok { get; }

    public string? Root { get; }

    public List<string> Files { get; }

    public static async Task<Repo> ReadAsync(WorkingCopyGit git, CancellationToken cancellationToken)
    {
        if (!await git.IsRepositoryAsync(cancellationToken).ConfigureAwait(false))
            return new Repo(false, null, []);
        var root = await git.TopLevelAsync(cancellationToken).ConfigureAwait(false);
        var files = PyText.SplitLines(await git.TrackedFilesAsync(cancellationToken).ConfigureAwait(false));
        return new Repo(true, root, files);
    }

    /// <summary>
    /// The tracked files a reference names: the same path, or a path ending with <c>/</c> and it, case ignored;
    /// <c>\</c> read as <c>/</c> and a leading <c>./</c> dropped.
    /// </summary>
    public List<string> Resolve(string reference)
    {
        var r = reference.Replace('\\', '/');
        if (r.StartsWith("./", StringComparison.Ordinal))
            r = r[2..];
        r = r.ToLowerInvariant();
        return [.. Files.Where(f => f.ToLowerInvariant() is var lower && (lower == r || lower.EndsWith("/" + r, StringComparison.Ordinal)))];
    }

    /// <summary>The lines of a tracked file, as <c>str.splitlines()</c> cuts them; read once.</summary>
    public List<string> Lines(string relative)
    {
        if (!_lines.TryGetValue(relative, out var lines))
            _lines[relative] = lines = PyText.SplitLines(Replacing.GetString(File.ReadAllBytes(Path.Combine(Root!, relative))));
        return lines;
    }
}
