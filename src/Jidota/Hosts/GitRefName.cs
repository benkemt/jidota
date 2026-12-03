namespace Jidota.Hosts;

/// <summary>
/// Checks a branch value from a ticket (<c>start_branch</c>) or built by jidota before it reaches
/// <c>git</c> (ARCHITECTURE.md §9.2, option injection). Ticket values are untrusted: a value starting
/// with <c>-</c> would be read by git as an option (<c>--upload-pack=x</c>).
/// </summary>
internal static class GitRefName
{
    /// <summary>
    /// <c>null</c> when <paramref name="branch"/> is a branch name git accepts, otherwise the reason.
    /// The rules of <c>git check-ref-format --branch</c>, checked without starting git, plus the
    /// leading <c>-</c> that git would take for an option.
    /// </summary>
    public static string? Validate(string branch)
    {
        if (branch.Length == 0)
            return "a branch name is empty";
        if (branch[0] == '-')
            return $"branch '{branch}' starts with '-'";
        // git check-ref-format --branch accepts "@" only by expanding it to the current branch: a
        // ticket value must name a branch, not depend on where the clone is.
        if (branch == "@")
            return "branch '@' is not a branch name";
        if (branch.Any(c => c < 0x20 || c == 0x7F || c is ' ' or '~' or '^' or ':' or '?' or '*' or '[' or '\\'))
            return $"branch '{branch}' holds a character git refuses in a ref name";
        if (branch.Contains("..", StringComparison.Ordinal) || branch.Contains("@{", StringComparison.Ordinal)
            || branch.Contains("//", StringComparison.Ordinal))
            return $"branch '{branch}' holds a sequence git refuses in a ref name";
        if (branch[0] == '/' || branch[^1] == '/' || branch[^1] == '.')
            return $"branch '{branch}' starts or ends with a character git refuses";
        if (branch.Split('/').Any(part => part.StartsWith('.') || part.EndsWith(".lock", StringComparison.Ordinal)))
            return $"branch '{branch}' has a part starting with '.' or ending with '.lock'";
        return null;
    }
}
