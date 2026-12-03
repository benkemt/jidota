using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Serialization;

namespace Jidota.Spec;

/// <summary>
/// A ticket read from its GitHub issue (ARCHITECTURE.md §5, §9.2). Every value is a typed field,
/// never executed or interpreted here.
/// </summary>
internal sealed record TicketIssue
{
    /// <summary><c>T&lt;n&gt;</c>.</summary>
    public required string Id { get; init; }

    /// <summary>The issue reference written at publication, <c>#&lt;n&gt;</c> (ticket 38).</summary>
    public string? Key { get; init; }

    /// <summary>The spec issue URL.</summary>
    public string? ParentSpec { get; init; }

    /// <summary><c>T&lt;n&gt;</c> ids of tickets of the same spec; empty when none.</summary>
    public required IReadOnlyList<string> DependsOn { get; init; }

    public string? CodeRepo { get; init; }

    public string? BaseCommit { get; init; }

    public string? StartBranch { get; init; }

    /// <summary>Files the ticket is expected to change; only compared, never opened (§9.2).</summary>
    public required IReadOnlyList<string> Touches { get; init; }

    /// <summary>The issue title without its <c>T&lt;n&gt; — </c> prefix.</summary>
    public required string Title { get; init; }

    /// <summary>A task done by a person: its title holds <c>[HUMAN]</c>.</summary>
    public bool IsHuman => Title.Contains(IssueParser.HumanTag, StringComparison.Ordinal);
}

/// <summary>A spec read from its GitHub issue: the yaml block has <c>child_specs</c> and no <c>id</c>.</summary>
internal sealed record SpecIssue
{
    public required string Title { get; init; }

    public required IReadOnlyList<SpecSource> Sources { get; init; }

    /// <summary>The ticket links filled at publication.</summary>
    public required IReadOnlyList<string> ChildSpecs { get; init; }

    public string? CodeRepo { get; init; }

    public string? BaseCommit { get; init; }

    /// <summary>The work items the spec delivers: its <c>(scope)</c> sources.</summary>
    public IEnumerable<SpecSource> ScopeItems => Sources.Where(s => s.Role == SourceRole.Scope);
}

internal enum SourceRole
{
    Scope,
    Context,
}

internal enum Tracker
{
    /// <summary><c>ADO #&lt;id&gt;</c>; the id is the work item number.</summary>
    AzureDevOps,

    /// <summary>A GitHub issue URL; the id is the URL.</summary>
    GitHub,

    /// <summary>Anything else a context line may cite, such as a document path.</summary>
    Other,
}

/// <summary>One line of a spec's <c>sources</c>: <c>&lt;reference&gt; (scope|context): &lt;title&gt;</c>.</summary>
internal sealed record SpecSource(SourceRole Role, Tracker Tracker, string Id, string? Title);

/// <summary>What an issue body turned out to be: exactly one of a ticket, a spec, or a reason.</summary>
internal abstract record ParsedIssue
{
    private ParsedIssue() { }

    public sealed record Ticket(TicketIssue Value) : ParsedIssue;

    public sealed record Spec(SpecIssue Value) : ParsedIssue;

    /// <summary>A validation error, with the reason the job shows. No partial ticket is kept.</summary>
    public sealed record Invalid(string Reason) : ParsedIssue;
}

/// <summary>
/// Turns a GitHub issue (title and body) into a typed ticket or spec, or a validation error, before
/// any side effect (ARCHITECTURE.md §9.2, §11 "Caught at validation"). Only the first fenced yaml
/// block of the body is read.
/// </summary>
internal static partial class IssueParser
{
    public const string HumanTag = "[HUMAN]";

    public const string InvalidTicketYaml = "invalid ticket yaml";
    public const string NeitherTicketNorSpec = "neither a ticket nor a spec";
    public const string DependsOnItself = "depends on itself";

    public static string UnknownDependency(string id, string specUrl) =>
        $"depends on '{id}', which is no ticket of spec {specUrl}";

    // The block regex of Graph/GraphNet (Ticket.cs): the first ```yaml (or ```yml) fence.
    [GeneratedRegex(@"```ya?ml\s*\n(.*?)```", RegexOptions.Singleline)]
    private static partial Regex YamlBlock();

    [GeneratedRegex(@"^T\d+$")]
    private static partial Regex TicketId();

    [GeneratedRegex(@"^T\d+\s*[—–-]\s*")]
    private static partial Regex TitlePrefix();

    [GeneratedRegex(@"^\s*sources\s*:\s*$")]
    private static partial Regex SourcesKey();

    [GeneratedRegex(@"^(?<indent>\s*-\s*)(?<item>.*)$")]
    private static partial Regex ListItem();

    // Each sources line marks its role right after the reference; the text after ':' is the title.
    [GeneratedRegex(@"^(?<ref>.+?)\s*\((?<role>scope|context)\)\s*(?::\s*(?<title>.*))?$")]
    private static partial Regex SourceLine();

    [GeneratedRegex(@"^ADO\s*#(?<id>\d+)$")]
    private static partial Regex AdoReference();

    [GeneratedRegex(@"^https://github\.com/[^/\s]+/[^/\s]+/issues/\d+$")]
    private static partial Regex GitHubIssueUrl();

    private static readonly IDeserializer Yaml = new DeserializerBuilder().Build();

    /// <summary>
    /// An item of the GitHub Project (poller and scheduler): without <c>child_specs</c> it is a
    /// ticket, so a missing <c>id</c> is <c>invalid ticket yaml</c> (§11, ticket 26).
    /// </summary>
    public static ParsedIssue ParseProjectItem(string title, string body) => Parse(title, body, projectItem: true);

    /// <summary>
    /// Any issue, such as a target of <c>jidota run</c> that may be a ticket or a spec: neither
    /// <c>id</c> nor <c>child_specs</c> is <c>neither a ticket nor a spec</c>.
    /// </summary>
    public static ParsedIssue Parse(string title, string body) => Parse(title, body, projectItem: false);

    /// <summary>
    /// Checks the <c>depends_on</c> of a ticket against the <c>T&lt;n&gt;</c> ids of its spec's tickets.
    /// Ids are compared whole and ordinally: <c>T3</c> never matches <c>T30</c>, as <c>#33</c> never
    /// matches <c>#330</c> (§11). Returns the reason of the first failing reference, or <c>null</c>.
    /// </summary>
    public static string? CheckDependencies(TicketIssue ticket, IEnumerable<string> specTicketIds, string specUrl)
    {
        var known = specTicketIds.ToHashSet(StringComparer.Ordinal);
        foreach (var id in ticket.DependsOn)
        {
            if (string.Equals(id, ticket.Id, StringComparison.Ordinal))
                return DependsOnItself;
            if (!known.Contains(id))
                return UnknownDependency(id, specUrl);
        }
        return null;
    }

    private static ParsedIssue Parse(string title, string body, bool projectItem)
    {
        var block = YamlBlock().Match(body.ReplaceLineEndings("\n"));
        if (!block.Success)
            return new ParsedIssue.Invalid(InvalidTicketYaml);

        var (yamlText, sources) = SplitSources(block.Groups[1].Value);
        if (ReadMapping(yamlText) is not { } meta)
            return new ParsedIssue.Invalid(InvalidTicketYaml);

        try
        {
            if (meta.ContainsKey("id"))
                return ReadTicket(title, meta);
            if (meta.ContainsKey("child_specs"))
                return new ParsedIssue.Spec(ReadSpec(title, meta, sources));
        }
        catch (MalformedValueException)
        {
            return new ParsedIssue.Invalid(InvalidTicketYaml);
        }

        return new ParsedIssue.Invalid(projectItem ? InvalidTicketYaml : NeitherTicketNorSpec);
    }

    private static ParsedIssue ReadTicket(string title, Dictionary<string, object?> meta)
    {
        // id is T<n>: anything else is malformed, so no other value reaches the job id or a path (§9.2).
        if (Scalar(meta, "id") is not { } id || !TicketId().IsMatch(id))
            return new ParsedIssue.Invalid(InvalidTicketYaml);

        return new ParsedIssue.Ticket(new TicketIssue
        {
            Id = id,
            Key = Scalar(meta, "key"),
            ParentSpec = Scalar(meta, "parent_spec"),
            DependsOn = Strings(meta, "depends_on"),
            CodeRepo = Scalar(meta, "code_repo"),
            BaseCommit = Scalar(meta, "base_commit"),
            StartBranch = Scalar(meta, "start_branch"),
            Touches = Strings(meta, "touches"),
            Title = TitlePrefix().Replace(title.Trim(), "", 1),
        });
    }

    private static SpecIssue ReadSpec(string title, Dictionary<string, object?> meta, IReadOnlyList<SpecSource> sources) => new()
    {
        Title = title.Trim(),
        Sources = sources,
        ChildSpecs = Strings(meta, "child_specs"),
        CodeRepo = Scalar(meta, "code_repo"),
        BaseCommit = Scalar(meta, "base_commit"),
    };

    /// <summary>
    /// Reads the <c>sources</c> lines from the raw text and blanks them for YAML. They cannot go
    /// through YAML: in <c>- ADO #1084 (scope): title</c>, <c>#</c> starts a comment and <c>: </c>
    /// can make a mapping or a syntax error out of a title.
    /// </summary>
    private static (string Yaml, IReadOnlyList<SpecSource> Sources) SplitSources(string block)
    {
        var lines = block.Split('\n');
        var sources = new List<SpecSource>();
        var inSources = false;
        for (var i = 0; i < lines.Length; i++)
        {
            if (SourcesKey().IsMatch(lines[i]))
            {
                inSources = true;
                continue;
            }

            var item = ListItem().Match(lines[i]);
            if (!inSources || !item.Success)
            {
                inSources = inSources && lines[i].Trim().Length == 0;
                continue;
            }

            if (ReadSource(item.Groups["item"].Value) is { } source)
                sources.Add(source);
            lines[i] = item.Groups["indent"].Value + "''";
        }
        return (string.Join('\n', lines), sources);
    }

    // A line with no (scope) or (context) marker has no role: it is not read.
    private static SpecSource? ReadSource(string item)
    {
        var line = SourceLine().Match(item.Trim().Trim('"', '\''));
        if (!line.Success)
            return null;

        var role = line.Groups["role"].Value == "scope" ? SourceRole.Scope : SourceRole.Context;
        var reference = line.Groups["ref"].Value.Trim();
        var title = line.Groups["title"].Success && line.Groups["title"].Value.Trim().Length > 0
            ? line.Groups["title"].Value.Trim()
            : null;

        var ado = AdoReference().Match(reference);
        if (ado.Success)
            return new SpecSource(role, Tracker.AzureDevOps, ado.Groups["id"].Value, title);
        if (GitHubIssueUrl().IsMatch(reference))
            return new SpecSource(role, Tracker.GitHub, reference, title);
        return new SpecSource(role, Tracker.Other, reference, title);
    }

    // null when the YAML is malformed or is not a mapping; an empty block is an empty mapping.
    private static Dictionary<string, object?>? ReadMapping(string yaml)
    {
        object? root;
        try
        {
            root = Yaml.Deserialize<object?>(yaml);
        }
        catch (YamlException)
        {
            return null;
        }

        return root switch
        {
            null => [],
            IDictionary<object, object?> map => map.ToDictionary(kv => kv.Key.ToString()!, kv => kv.Value, StringComparer.Ordinal),
            _ => null,
        };
    }

    private sealed class MalformedValueException : Exception;

    // A scalar field; empty means absent. A list or a mapping where a scalar is expected is malformed.
    private static string? Scalar(Dictionary<string, object?> meta, string field) =>
        meta.GetValueOrDefault(field) switch
        {
            null => null,
            string { Length: 0 } => null,
            string s => s,
            _ => throw new MalformedValueException(),
        };

    // A list of scalars. A single scalar is one item: `touches` may be a string, and a lone
    // `depends_on: T1` keeps its dependency rather than dropping it.
    private static IReadOnlyList<string> Strings(Dictionary<string, object?> meta, string field) =>
        meta.GetValueOrDefault(field) switch
        {
            null => [],
            string { Length: 0 } => [],
            string s => [s],
            IList<object?> items => [.. items.Select(item => item is string { Length: > 0 } s ? s : throw new MalformedValueException())],
            _ => throw new MalformedValueException(),
        };
}
