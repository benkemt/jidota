using System.Text.RegularExpressions;
using Jidota.Hosts;
using Jidota.Spec;

namespace Jidota.BranchToPr;

/// <summary>A ticket or spec that cannot be loaded (<c>FactoryError</c> of <c>factory.py</c>); the message says why.</summary>
internal sealed class TicketLoadException(string message) : Exception(message);

/// <summary>
/// The yaml of tickets and specs as <c>factory.py</c> reads it (<c>parse_yaml</c>, <c>first_yaml</c>): flat <c>name: value</c>,
/// <c>name: [a, b]</c> and block lists, a <c>&lt;placeholder&gt;</c> read as no value. Not the YamlDotNet parser of
/// <see cref="IssueParser"/>: <c>branch_to_pr.py</c> found tickets, keys and sources with this one, and the JSON of
/// <c>collect</c> must be the one it wrote (Invariant 12).
/// </summary>
internal static partial class FlatYaml
{
    [GeneratedRegex(@"```ya?ml\s*\n(.*?)```", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex YamlBlock();

    [GeneratedRegex(@"^([A-Za-z_][\w-]*):\s*(.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex Field();

    [GeneratedRegex(@"^\s*-\s+(.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex Item();

    /// <summary>A value: a <see cref="string"/>, a <see cref="List{T}"/> of strings, or <c>null</c>.</summary>
    public static Dictionary<string, object?> First(string text) =>
        YamlBlock().Match(text) is { Success: true } m ? Parse(m.Groups[1].Value) : [];

    public static Dictionary<string, object?> Parse(string block)
    {
        var data = new Dictionary<string, object?>(StringComparer.Ordinal);
        string? current = null;
        foreach (var line in PyText.SplitLines(block))
        {
            if (PyText.Strip(line).Length == 0 || line.TrimStart().StartsWith('#'))
                continue;
            var field = Field().Match(line);
            if (field.Success && !PyText.IsSpace(line[0]))
            {
                var (name, value) = (field.Groups[1].Value, PyText.Strip(field.Groups[2].Value));
                current = value.Length == 0 ? name : null;
                if (value.Length == 0 || (value.StartsWith('<') && value.EndsWith('>')))
                    data[name] = null;
                else if (value.StartsWith('[') && value.EndsWith(']'))
                    data[name] = value[1..^1].Split(',').Where(v => PyText.Strip(v).Length > 0).Select(Unquote).ToList();
                else
                    data[name] = Unquote(value);
            }
            else if (current is not null && Item().Match(line) is { Success: true } item)
            {
                if (data.GetValueOrDefault(current) is not List<string> list)
                    data[current] = list = [];
                list.Add(Unquote(item.Groups[1].Value));
            }
        }
        return data;
    }

    /// <summary><c>meta.get(name)</c> as text: a string, or <c>null</c> for no value or a list.</summary>
    public static string? Text(Dictionary<string, object?> meta, string name) => meta.GetValueOrDefault(name) as string;

    private static string Unquote(string value)
    {
        value = PyText.Strip(value);
        return value.Length >= 2 && value[0] == value[^1] && value[0] is '"' or '\'' ? value[1..^1] : value;
    }
}

/// <summary>A spec: local (<c>specs/&lt;slug&gt;/spec.md</c>) or a GitHub issue (<c>Spec</c> of <c>factory.py</c>).</summary>
internal sealed class FactorySpec
{
    public required string Ref { get; init; }

    public required string Title { get; init; }

    public required string Raw { get; init; }

    public required string Slug { get; init; }

    /// <summary>The spec folder, relative to the working copy as given; <c>null</c> for a GitHub spec.</summary>
    public string? Folder { get; init; }

    public string? Repository { get; init; }

    public int? Number { get; init; }
}

/// <summary>A ticket of the code factory (<c>Ticket</c> of <c>factory.py</c>).</summary>
internal sealed class FactoryTicket
{
    public const string HumanTag = "[HUMAN]";

    /// <summary>Issue URL or local path relative to the working copy.</summary>
    public required string Ref { get; init; }

    public required string Id { get; init; }

    /// <summary><c>#36</c>, or <c>null</c> for an unpublished local ticket.</summary>
    public string? Key { get; init; }

    /// <summary>Without the <c>T4 — </c> prefix.</summary>
    public required string Title { get; init; }

    public required string Raw { get; init; }

    public required FactorySpec Spec { get; init; }

    /// <summary>The GitHub issue state, upper-cased; <c>null</c> for a local ticket.</summary>
    public string? State { get; init; }

    public bool Human => Title.Contains(HumanTag, StringComparison.Ordinal);

    /// <summary><c>T&lt;n&gt; - &lt;title&gt; (&lt;key&gt;)</c>, or <c>(&lt;slug&gt;)</c> for a local ticket with no key.</summary>
    public string Subject => $"{Id} - {Title} ({Key ?? Spec.Slug})";
}

/// <summary>
/// The loaders of <c>factory.py</c> that <c>branch_to_pr.py</c> used (<c>load_ticket</c>, <c>ticket_from_file</c>,
/// <c>local_spec</c>, <c>github_spec</c>, <c>Spec.tickets</c>), reading files under the working copy and issues through
/// <see cref="GitHubHost"/>. Every file is read as Python reads text: UTF-8, line endings made <c>\n</c>.
/// </summary>
internal sealed partial class FactoryTickets(GitHubHost github, string workingCopy)
{
    [GeneratedRegex(@"^#\s+(.+)$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex H1();

    [GeneratedRegex(@"^T\d+\s*[—–-]\s*", RegexOptions.CultureInvariant)]
    private static partial Regex TicketPrefix();

    [GeneratedRegex(@"^Spec\s.*?\s—\s", RegexOptions.CultureInvariant)]
    private static partial Regex SpecPrefix();

    [GeneratedRegex(@"^https://github\.com/([^/\s]+)/([^/\s]+)/issues/(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    public static partial Regex GitHubUrl();

    [GeneratedRegex(@"^([^/\s#]+)/([^/\s#]+)#(\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex GitHubShort();

    /// <summary>
    /// The order of <c>sorted()</c> on paths: case ignored on Windows, where <c>pathlib</c> compares paths case-folded, exact
    /// elsewhere.
    /// </summary>
    public static StringComparer PathOrder => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>The absolute path of a path relative to the working copy.</summary>
    public string Full(string path) => Path.GetFullPath(Path.Combine(workingCopy, path));

    /// <summary><c>local_ref</c>: the path relative to the working copy, with <c>/</c>.</summary>
    public string LocalRef(string path) => Path.GetRelativePath(workingCopy, Full(path)).Replace('\\', '/');

    /// <summary><c>gh_ref</c>: <c>owner/repo</c> and the number of an issue URL or <c>owner/repo#n</c>.</summary>
    public static (string Repository, int Number)? GitHubRef(string value) =>
        (GitHubUrl().Match(value) is { Success: true } url ? url : GitHubShort().Match(value)) is { Success: true } m
            ? ($"{m.Groups[1].Value}/{m.Groups[2].Value}", (int)PyText.Integer(m.Groups[3].Value))
            : null;

    /// <summary><c>load_ticket</c>: a GitHub issue, or a <c>specs/&lt;slug&gt;/tickets/T&lt;n&gt;.md</c>.</summary>
    public async Task<FactoryTicket> LoadTicketAsync(string reference, CancellationToken cancellationToken)
    {
        if (GitHubRef(reference) is var (repository, number))
        {
            var issue = await IssueAsync(repository, number, cancellationToken).ConfigureAwait(false);
            var meta = FlatYaml.First(issue.Body);
            if (FlatYaml.Text(meta, "id") is { Length: > 0 })
                return await FromIssueAsync(issue.Url, issue.Number, issue.Title, issue.Body, issue.State, null, cancellationToken).ConfigureAwait(false);
            if (meta.ContainsKey("child_specs"))
                throw new TicketLoadException($"{reference} is a spec, not a ticket");
            throw new TicketLoadException($"{reference}: neither a ticket (yaml id) nor a spec (yaml child_specs)");
        }
        var path = Full(reference);
        if (Directory.Exists(path) && File.Exists(Path.Combine(path, "spec.md")))
            throw new TicketLoadException($"{reference} is a spec, not a ticket");
        if (Path.GetFileName(path) == "spec.md")
        {
            LocalSpec(reference);
            throw new TicketLoadException($"{reference} is a spec, not a ticket");
        }
        if (File.Exists(path) && Path.GetFileName(Path.GetDirectoryName(path)) == "tickets")
            return FromFile(reference);
        throw new TicketLoadException($"'{reference}' is not a GitHub issue, a specs/<slug>/spec.md or a specs/<slug>/tickets/T<n>.md");
    }

    /// <summary><c>ticket_from_file</c>; the spec is <c>../spec.md</c> unless given.</summary>
    public FactoryTicket FromFile(string path, FactorySpec? spec = null)
    {
        var text = PyFile.Read(Full(path));
        var meta = FlatYaml.First(text);
        if (FlatYaml.Text(meta, "id") is not { Length: > 0 } id)
            throw new TicketLoadException($"{Native(path)}: no 'id' in the first yaml block");
        var h1 = H1().Match(text);
        spec ??= LocalSpec(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(path)) ?? "", "spec.md"));
        return new FactoryTicket
        {
            Ref = LocalRef(path), Id = id, Key = FlatYaml.Text(meta, "key") is { Length: > 0 } key ? key : null,
            Title = h1.Success ? TicketPrefix().Replace(PyText.Strip(h1.Groups[1].Value), "", 1) : Path.GetFileNameWithoutExtension(path),
            Raw = text, Spec = spec,
        };
    }

    /// <summary><c>local_spec</c>: <c>specs/&lt;slug&gt;/spec.md</c>, titled by its H1 without the <c>Spec … — </c> prefix.</summary>
    public FactorySpec LocalSpec(string path)
    {
        if (!File.Exists(Full(path)))
            throw new TicketLoadException($"{Native(path)}: spec not found");
        var text = PyFile.Read(Full(path));
        var folder = Path.GetDirectoryName(path) ?? "";
        var title = H1().Match(text);
        return new FactorySpec
        {
            Ref = LocalRef(path), Title = SpecTitle(title.Success ? title.Groups[1].Value : Path.GetFileName(Full(folder))),
            Raw = text, Slug = Path.GetFileName(Full(folder)), Folder = folder,
        };
    }

    /// <summary><c>Spec.tickets</c>: the files of <c>tickets/*.md</c> sorted by path, or the sub-issues of the spec issue.</summary>
    public async Task<List<FactoryTicket>> TicketsOfAsync(FactorySpec spec, CancellationToken cancellationToken)
    {
        if (spec.Folder is not null)
        {
            var folder = Full(Path.Combine(spec.Folder, "tickets"));
            IEnumerable<string> names = Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.md").Select(f => Path.GetFileName(f)).Order(PathOrder) : [];
            return [.. names.Select(name => FromFile(Path.Combine(spec.Folder, "tickets", name), spec))];
        }
        IReadOnlyList<GitHubIssue> subs;
        try
        {
            subs = await github.SubIssuesAsync(spec.Repository!, spec.Number!.Value, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is CliFailureException or ArgumentException or ProcessStartException)
        {
            throw new TicketLoadException(e.Message);
        }
        var tickets = new List<FactoryTicket>();
        foreach (var sub in subs)
            tickets.Add(await FromIssueAsync(sub.Url, sub.Number, sub.Title, sub.Body, sub.State, spec, cancellationToken).ConfigureAwait(false));
        return tickets;
    }

    // ticket_from_issue: the spec is the issue of parent_spec unless given.
    private async Task<FactoryTicket> FromIssueAsync(string url, int number, string title, string body, string state, FactorySpec? spec,
        CancellationToken cancellationToken)
    {
        var meta = FlatYaml.First(body);
        if (FlatYaml.Text(meta, "id") is not { Length: > 0 } id)
            throw new TicketLoadException($"{url}: no 'id' in the first yaml block, not a ticket");
        if (spec is null)
        {
            var parent = FlatYaml.Text(meta, "parent_spec");
            if (GitHubRef(parent ?? "") is not var (repository, parentNumber))
                throw new TicketLoadException($"{url}: parent_spec is not a GitHub issue URL: {PyRepr(parent)}");
            spec = await GitHubSpecAsync(repository, parentNumber, cancellationToken).ConfigureAwait(false);
        }
        var cleanTitle = TicketPrefix().Replace(PyText.Strip(title), "", 1);
        return new FactoryTicket
        {
            Ref = url, Id = id, Key = $"#{number}", Title = cleanTitle, Raw = $"# {id} — {cleanTitle}\n\n{body}", Spec = spec,
            State = state.ToUpperInvariant(),
        };
    }

    // github_spec: the issue's title and body.
    private async Task<FactorySpec> GitHubSpecAsync(string repository, int number, CancellationToken cancellationToken)
    {
        var issue = await IssueAsync(repository, number, cancellationToken).ConfigureAwait(false);
        return new FactorySpec
        {
            Ref = issue.Url, Title = SpecTitle(issue.Title), Raw = $"# {issue.Title}\n\n{issue.Body}", Slug = $"gh-{number}",
            Repository = repository, Number = number,
        };
    }

    private async Task<GitHubIssue> IssueAsync(string repository, int number, CancellationToken cancellationToken)
    {
        try
        {
            return await github.IssueAsync(repository, number, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is CliFailureException or ArgumentException or ProcessStartException)
        {
            throw new TicketLoadException(e.Message);
        }
    }

    private static string SpecTitle(string title) => PyText.Strip(SpecPrefix().Replace(title, "", 1));

    // str(path) in a message: the OS separators.
    private static string Native(string path) => path.Replace('/', Path.DirectorySeparatorChar);

    // repr() of a string or None, in the parent_spec message.
    private static string PyRepr(string? value) => value is null ? "None" : $"'{value}'";
}
