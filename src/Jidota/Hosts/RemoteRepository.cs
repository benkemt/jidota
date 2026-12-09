using System.Text.RegularExpressions;

namespace Jidota.Hosts;

internal enum HostKind
{
    GitHub,
    AzureDevOps,
}

/// <summary>
/// The code repository a <c>code_repo</c> remote names, recognised with the patterns of
/// <c>factory.py</c> (<c>Host.from_origin</c>; ARCHITECTURE.md §9.2 Validation).
/// </summary>
/// <param name="Owner">GitHub owner, or Azure DevOps organisation.</param>
/// <param name="Project">Azure DevOps project; <c>null</c> on GitHub.</param>
/// <param name="Name">The repository name.</param>
internal sealed partial record RemoteRepository(HostKind Kind, string Owner, string? Project, string Name)
{
    public const string UnknownHost = "unknown host";

    [GeneratedRegex(@"github\.com[:/]([^/]+)/([^/]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex OriginGitHub();

    [GeneratedRegex(@"dev\.azure\.com/([^/]+)/([^/]+)/_git/([^/]+?)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex OriginAdo();

    [GeneratedRegex(@"ssh\.dev\.azure\.com:v3/([^/]+)/([^/]+)/([^/]+?)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex OriginAdoSsh();

    [GeneratedRegex(@"([^/.@]+)\.visualstudio\.com/(?:DefaultCollection/)?([^/]+)/_git/([^/]+?)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex OriginVisualStudio();

    /// <summary>
    /// <c>&lt;host&gt;/&lt;repo&gt;</c>: <c>github.com/&lt;owner&gt;/&lt;name&gt;</c> or
    /// <c>dev.azure.com/&lt;organisation&gt;/&lt;project&gt;/&lt;name&gt;</c>, lower-cased. It names the clone
    /// folder and decides which tickets share a repository for the touches check (§7.4), so every
    /// form of one repository's remote (HTTPS, SSH, <c>visualstudio.com</c>, any case) gives the same key.
    /// </summary>
    public string Key => (Kind == HostKind.GitHub
        ? $"github.com/{Owner}/{Name}"
        : $"dev.azure.com/{Owner}/{Project}/{Name}").ToLowerInvariant();

    /// <summary>The repository, or <c>null</c> for a remote that is <see cref="UnknownHost"/>.</summary>
    public static RemoteRepository? Parse(string codeRepo)
    {
        var url = codeRepo.Trim();
        if (OriginGitHub().Match(url) is { Success: true } gh)
            return Checked(new RemoteRepository(HostKind.GitHub, gh.Groups[1].Value, null, gh.Groups[2].Value));

        return AzureDevOpsParts(url) is var (organisation, project, name)
            ? Checked(new RemoteRepository(HostKind.AzureDevOps, organisation, project, name))
            : null;
    }

    /// <summary>
    /// The organisation, project and repository of an Azure DevOps remote — the first of <c>ORIGIN_ADO</c>,
    /// <c>ORIGIN_ADO_SSH</c>, <c>ORIGIN_VS</c> that matches, URL-decoded — or <c>null</c>. Not checked as folder names: for
    /// <c>jidota workitems</c>, which only passes them to <c>az</c> (<c>org_project</c> of <c>workitems.py</c>, ticket 40).
    /// </summary>
    public static (string Organisation, string Project, string Name)? AzureDevOpsParts(string url)
    {
        var ado = OriginAdo().Match(url);
        if (!ado.Success)
            ado = OriginAdoSsh().Match(url);
        if (!ado.Success)
            ado = OriginVisualStudio().Match(url);
        if (!ado.Success)
            return null;

        // Azure DevOps names may be URL-encoded (a space as %20), as factory.py unquotes them.
        return (Uri.UnescapeDataString(ado.Groups[1].Value), Uri.UnescapeDataString(ado.Groups[2].Value),
            Uri.UnescapeDataString(ado.Groups[3].Value));
    }

    // The parts become folder names (the clone folder): a part that is empty, "." or "..", or holds a
    // separator, a control character or a character Windows refuses in a file name is refused (§9.2,
    // path traversal), so the remote is an unknown host.
    private static RemoteRepository? Checked(RemoteRepository repository)
    {
        string?[] parts = [repository.Owner, repository.Project, repository.Name];
        return parts.Where(p => p is not null).All(p => IsSafePart(p!)) ? repository : null;
    }

    private static bool IsSafePart(string part) =>
        part.Trim().Length > 0
        && part is not "." and not ".."
        && !part.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|');
}
