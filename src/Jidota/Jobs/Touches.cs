namespace Jidota.Jobs;

/// <summary>
/// Whether two jobs may run at the same time on the same files (ARCHITECTURE.md §7.4), ported from
/// <c>overlap()</c> and <c>norm_path()</c> of <c>factory.py</c>.
/// </summary>
internal static class Touches
{
    /// <summary>What <see cref="Overlap"/> returns when a side has no <c>touches</c>.</summary>
    public const string NoTouches = "(no touches: overlaps every job)";

    /// <summary>
    /// The paths two tickets share, empty when they may run together. Computed only between tickets
    /// of the same code repository (the repository key of <see cref="Hosts.RemoteRepository"/>):
    /// tickets of two repositories never overlap. A path ending with <c>/</c> covers what is under it;
    /// an empty or missing <c>touches</c> overlaps everything, so such a ticket runs alone in its
    /// repository.
    /// </summary>
    public static IReadOnlyList<string> Overlap(
        string repositoryA, IReadOnlyList<string>? touchesA, string repositoryB, IReadOnlyList<string>? touchesB)
    {
        if (!string.Equals(repositoryA, repositoryB, StringComparison.Ordinal))
            return [];
        return Overlap(touchesA, touchesB);
    }

    /// <summary><c>overlap(a, b)</c> of <c>factory.py</c>, for two tickets of one repository.</summary>
    public static IReadOnlyList<string> Overlap(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        if (a is not { Count: > 0 } || b is not { Count: > 0 })
            return [NoTouches];

        var shared = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var x in a.Select(NormalizePath))
        {
            foreach (var y in b.Select(NormalizePath))
            {
                if (x == y || (x.EndsWith('/') && y.StartsWith(x, StringComparison.Ordinal)))
                    shared.Add(y);
                else if (y.EndsWith('/') && x.StartsWith(y, StringComparison.Ordinal))
                    shared.Add(x);
            }
        }
        return [.. shared];
    }

    /// <summary><c>\</c> → <c>/</c>, leading <c>./</c> removed, lower-cased.</summary>
    public static string NormalizePath(string path)
    {
        path = path.Trim().Replace('\\', '/');
        while (path.StartsWith("./", StringComparison.Ordinal))
            path = path[2..];
        return path.ToLowerInvariant();
    }
}
