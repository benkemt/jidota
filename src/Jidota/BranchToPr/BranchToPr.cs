using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jidota.Hosts;
using Jidota.Spec;

namespace Jidota.BranchToPr;

/// <summary>
/// An error of <c>collect</c> or <c>open</c> (<c>FactoryError</c> of the script): printed as <c>{"error": …}</c> with its
/// <see cref="Extra"/> fields, exit <see cref="Code"/>.
/// </summary>
internal sealed class BranchToPrException(string message, int code = BranchToPr.Error, JsonObject? extra = null) : Exception(message)
{
    public int Code { get; } = code;

    public JsonObject Extra { get; } = extra ?? [];
}

/// <summary>Where <c>collect</c> finds tickets besides the files of <c>specs/</c>: the jobs, and the issues repository.</summary>
/// <param name="IssuesRepository">The issues repository of <c>config.json</c>; <c>null</c> without one.</param>
/// <param name="IssuesMissing">Why there is no issues repository to look in.</param>
internal sealed record TicketSources(IJobSource Jobs, string? IssuesRepository, string? IssuesMissing);

/// <summary>
/// <c>jidota pr collect | open</c>, ported from <c>branch_to_pr.py</c> (ticket 39): the same arguments, the same JSON on
/// stdout and the same exit codes — 0 ok, 1 error, 2 nothing to propose (Invariant 12; the branch-to-pr <c>SKILL.md</c> routes
/// on them). The script used <c>factory.py</c>; this uses the git, GitHub and Azure DevOps hosts of jidota.
/// </summary>
/// <remarks>
/// A ticket is looked up, in this order: the jobs of the jidota database by commit subject, the files of
/// <c>specs/*/tickets/</c>, then an issue of the issues repository of <c>config.json</c> (ticket 39 — the board and
/// <c>~/.claude/spec-factory.json</c> of the script are gone). A source that is missing is skipped, and the reason of a subject
/// left unresolved says so.
/// </remarks>
internal sealed partial class BranchToPr(WorkingCopyGit git, GitHubHost github, AzureDevOpsHost azure, JidotaPaths paths, TicketSources sources)
{
    public const int Ok = 0;
    public const int Error = 1;
    public const int NothingToPropose = 2;

    /// <summary>The longest description Azure DevOps keeps (<c>ADO_DESCRIPTION_MAX</c>).</summary>
    public const int DescriptionMax = AzureDevOpsHost.DescriptionMax;

    [GeneratedRegex(@"^(T\d+) - (.+) \(([^()]+)\)$", RegexOptions.CultureInvariant)]
    private static partial Regex Subject();

    [GeneratedRegex(@" - round \d+$", RegexOptions.CultureInvariant)]
    private static partial Regex Round();

    [GeneratedRegex(@"^Merged PR \d+: ", RegexOptions.CultureInvariant)]
    private static partial Regex AdoMerged();

    [GeneratedRegex(@" \(#\d+\)$", RegexOptions.CultureInvariant)]
    private static partial Regex GitHubSquash();

    [GeneratedRegex(@"^(ADO #(\d+)|https://github\.com/\S+)\s*\((scope|context)\)\s*:?\s*(.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SourceLine();

    [GeneratedRegex(@"^## ADO #(\d+) — .*?$.*?^- URL: (\S+)", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex SourceUrl();

    [GeneratedRegex(@"(^|/)(tests?|specs?|__tests__)/|(test|tests|spec)s?\.[^/]+$|[._-](test|tests|spec)\.[^/]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TestPath();

    [GeneratedRegex(@"[^\w.-]+", RegexOptions.CultureInvariant)]
    private static partial Regex UnsafeName();

    private readonly FactoryTickets _tickets = new(github, git.Directory);

    // --- branches ------------------------------------------------------------------------------------------------------

    /// <summary>The repository of origin, which decides the host of the PR (<c>Host.from_origin</c>).</summary>
    private async Task<RemoteRepository> HostAsync(CancellationToken cancellationToken)
    {
        var url = await git.OriginUrlAsync(cancellationToken).ConfigureAwait(false);
        if (url.Length == 0)
            throw new BranchToPrException("no 'origin' remote: a draft PR needs one");
        return RemoteRepository.Parse(url) ?? throw new BranchToPrException($"origin {url} is neither GitHub nor Azure DevOps: no draft PR");
    }

    private static JsonObject HostJson(RemoteRepository host) => host.Kind == HostKind.GitHub
        ? new JsonObject { ["kind"] = "github", ["repo"] = $"{host.Owner}/{host.Name}", ["org"] = null, ["project"] = null }
        : new JsonObject { ["kind"] = "ado", ["repo"] = host.Name, ["org"] = host.Owner, ["project"] = host.Project };

    private sealed record Refs(string Base, string Head, bool Push, JsonObject Json);

    /// <summary><c>branches</c>: which refs the PR compares, and whether the source must be pushed first.</summary>
    private async Task<Refs> BranchesAsync(string source, string destination, CancellationToken cancellationToken)
    {
        if (source == destination)
            throw new BranchToPrException("source and destination are the same branch");
        var fetchError = await git.FetchOriginAsync(cancellationToken).ConfigureAwait(false);
        var baseRef = $"origin/{destination}";
        if (!await git.HasRefAsync(baseRef, cancellationToken).ConfigureAwait(false))
            throw new BranchToPrException($"{destination} is not on origin: a PR targets a branch of the remote, and this skill never pushes the destination");
        var (local, remote) = ($"refs/heads/{source}", $"refs/remotes/origin/{source}");
        var hasLocal = await git.HasRefAsync(local, cancellationToken).ConfigureAwait(false);
        var hasRemote = await git.HasRefAsync(remote, cancellationToken).ConfigureAwait(false);
        if (!hasLocal && !hasRemote)
            throw new BranchToPrException($"branch {source} found neither locally nor on origin");
        var (ahead, behind) = (0, 0);
        if (hasLocal && hasRemote)
        {
            ahead = await git.CountAsync($"{remote}..{local}", cancellationToken).ConfigureAwait(false);
            behind = await git.CountAsync($"{local}..{remote}", cancellationToken).ConfigureAwait(false);
            if (ahead > 0 && behind > 0)
                throw new BranchToPrException($"{source} and origin/{source} have diverged ({ahead} local, {behind} remote commits): " +
                                              "integrate origin first, this skill never force-pushes");
        }
        var head = hasLocal ? local : remote;
        if (behind > 0)
            head = remote;
        var push = hasLocal && (ahead > 0 || !hasRemote);
        var current = await git.CurrentBranchAsync(cancellationToken).ConfigureAwait(false);
        var dirty = current == source && (await git.TrackedChangesAsync(cancellationToken).ConfigureAwait(false)).Length > 0;
        return new Refs(baseRef, head, push, new JsonObject
        {
            ["source"] = source, ["destination"] = destination, ["base"] = baseRef, ["head"] = head, ["push"] = push,
            ["ahead_of_origin"] = ahead, ["behind_origin"] = behind, ["uncommitted_on_source"] = dirty,
            ["fetch"] = fetchError is null ? "ok" : $"failed: {fetchError}",
        });
    }

    private sealed record Commit(string Sha, string Short, string Subject)
    {
        public JsonObject Json() => new() { ["sha"] = Sha, ["short"] = Short, ["subject"] = Subject };
    }

    private async Task<List<Commit>> CommitsAsync(string baseRef, string head, CancellationToken cancellationToken)
    {
        var output = await git.CommitsAsync($"{baseRef}..{head}", cancellationToken).ConfigureAwait(false);
        return [.. output.Split('\n').Where(line => line.Length > 0).Select(line => line.Split('\x1f'))
            .Select(parts => new Commit(parts[0], parts.ElementAtOrDefault(1) ?? "", parts.ElementAtOrDefault(2) ?? ""))];
    }

    /// <summary>
    /// <c>factory_subjects</c>: the ticket subjects a commit may carry — a factory commit, a round, or a host squash of one.
    /// <c>T1 - Title (#36) (#12)</c> gives both readings; the caller keeps the one a ticket answers to.
    /// </summary>
    internal static List<string> FactorySubjects(string subject)
    {
        var s = Round().Replace(AdoMerged().Replace(PyText.Strip(subject), "", 1), "", 1);
        return [.. new[] { GitHubSquash().Replace(s, "", 1), s }.Where(c => Subject().IsMatch(c)).Distinct()];
    }

    private sealed record Preview(JsonNode? Conflicts, bool? AddsNothing);

    /// <summary>
    /// <c>merge_preview</c>: what merging head into base gives, from <c>git merge-tree</c> (git 2.38+), without touching any
    /// tree — the conflicted files, and whether the result is base itself (the work is already there, as after a squash-merge).
    /// </summary>
    private async Task<Preview> MergePreviewAsync(string baseRef, string head, CancellationToken cancellationToken)
    {
        var result = await git.MergeTreeAsync(baseRef, head, cancellationToken).ConfigureAwait(false);
        if (result.TimedOut || result.ExitCode is not (0 or 1))
            return new Preview(null, null);
        var lines = result.Stdout.Replace("\r\n", "\n").Split('\n');
        if (lines.Length > 0 && lines[^1].Length == 0)
            lines = lines[..^1];
        var tree = lines.Length > 0 ? lines[0].Trim() : "";
        var conflicts = new JsonArray();
        if (result.ExitCode == 1)
            foreach (var line in lines.Skip(1).Where(l => l.Trim().Length > 0))
                conflicts.Add(line);
        var addsNothing = result.ExitCode == 0 && tree == await git.TreeAsync(baseRef, cancellationToken).ConfigureAwait(false);
        return new Preview(conflicts, addsNothing);
    }

    private async Task<(List<Commit> Commits, Preview Preview)> EnsureWorkAsync(string source, string destination, Refs refs,
        CancellationToken cancellationToken)
    {
        var found = await CommitsAsync(refs.Base, refs.Head, cancellationToken).ConfigureAwait(false);
        var preview = await MergePreviewAsync(refs.Base, refs.Head, cancellationToken).ConfigureAwait(false);
        if (found.Count == 0 || preview.AddsNothing == true)
        {
            var why = found.Count == 0
                ? "every commit of the source is in it"
                : "merging the source changes nothing: its work is already there (squash-merged?)";
            throw new BranchToPrException($"{source} has nothing to propose to origin/{destination}: {why}", NothingToPropose);
        }
        return (found, preview);
    }

    private async Task<JsonObject> DiffAsync(string baseRef, string head, CancellationToken cancellationToken)
    {
        var range = $"{baseRef}...{head}";
        var rows = (await git.NameStatusAsync(range, cancellationToken).ConfigureAwait(false)).Split('\n');
        var files = rows.Where(r => PyText.Strip(r).Length > 0).Select(r => r.Split('\t')).Select(p => (Status: p[0], Path: p[^1])).ToList();
        return new JsonObject
        {
            ["range"] = range,
            ["files"] = new JsonArray([.. files.Select(f => (JsonNode)new JsonObject { ["status"] = f.Status, ["path"] = f.Path })]),
            ["tests"] = new JsonArray([.. files.Where(f => TestPath().IsMatch(f.Path)).Select(f => (JsonNode)f.Path)]),
            ["stat"] = await git.ShortStatAsync(range, cancellationToken).ConfigureAwait(false),
        };
    }

    /// <summary><c>.git/branch-to-pr/&lt;source&gt;/</c> of the git directory shared by the worktrees: outside the working tree.</summary>
    private async Task<string> WorkFolderAsync(string source, CancellationToken cancellationToken)
    {
        var common = await git.CommonDirectoryAsync(cancellationToken).ConfigureAwait(false);
        return Path.GetFullPath(Path.Combine(git.Directory, common, "branch-to-pr", UnsafeName().Replace(source, "-")));
    }

    private static string Posix(string path) => path.Replace('\\', '/');

    // --- tickets -------------------------------------------------------------------------------------------------------

    /// <summary><c>local_tickets</c>: subject → file of every local ticket of <c>specs/*/tickets/T*.md</c>; one that cannot be read is left out.</summary>
    private Dictionary<string, string> LocalTickets()
    {
        var specs = _tickets.Full("specs");
        var paths = Directory.Exists(specs)
            ? Directory.EnumerateDirectories(specs)
                .Select(spec => Path.Combine(spec, "tickets"))
                .Where(Directory.Exists)
                .SelectMany(tickets => Directory.EnumerateFiles(tickets, "T*.md"))
                .Select(file => Path.GetRelativePath(git.Directory, file))
                .Order(FactoryTickets.PathOrder)
            : Enumerable.Empty<string>();
        var local = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            try
            {
                local[_tickets.FromFile(path).Subject] = path;
            }
            catch (Exception e) when (e is TicketLoadException or IOException or System.Text.DecoderFallbackException)
            {
            }
        }
        return local;
    }

    /// <summary><c>published_url</c>: the issue URL of a local ticket once its spec folder is published.</summary>
    private string? PublishedUrl(string path)
    {
        var state = _tickets.Full(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(path)) ?? "", "published.json"));
        if (!File.Exists(state))
            return null;
        var ticket = (JsonNode.Parse(PyFile.Read(state)) as JsonObject)?["tickets"]?[Path.GetFileNameWithoutExtension(path)];
        return ticket is null ? null : PyJsonText.Str(ticket["url"]);
    }

    private sealed record Found(string? Load, string? Ref, BranchJob? Job, string How);

    /// <summary>
    /// <c>find_ticket</c>: the ticket of a factory commit subject — a job of the database, then a local ticket file, then an
    /// issue of the issues repository. A local ticket is loaded from its file, which keeps the spec folder and its
    /// <c>source.md</c>, and shown by its GitHub issue once published.
    /// </summary>
    private Found FindTicket(string subject, JobLookup jobs, Dictionary<string, string> local)
    {
        if (jobs.Jobs.LastOrDefault(j => j.Subject == subject) is { } job)
            return new Found(job.TicketUrl, job.TicketUrl, job, "jidota job");
        if (local.TryGetValue(subject, out var path))
        {
            var reference = _tickets.LocalRef(path);
            return new Found(reference, PublishedUrl(path) ?? reference, null, "local ticket file");
        }
        var key = Subject().Match(subject).Groups[3].Value;
        if (key.StartsWith('#') && key.Length > 1 && key[1..].All(char.IsDigit) && sources.IssuesRepository is { } repo)
        {
            var url = $"https://github.com/{repo}/issues/{key[1..]}";
            return new Found(url, url, null, "config.json issues repository");
        }
        var skipped = new[] { jobs.Missing is null ? null : $"jidota jobs not looked in: {jobs.Missing}",
                              sources.IssuesMissing is null ? null : $"issues repository not looked in: {sources.IssuesMissing}" }
            .Where(s => s is not null);
        var reason = "no jidota job, no local ticket, no GitHub repo for the key";
        return new Found(null, null, null, skipped.Any() ? $"{reason} ({string.Join("; ", skipped)})" : reason);
    }

    /// <summary><c>spec_folder</c>: the local <c>specs/&lt;slug&gt;/</c> of a spec, also for a spec loaded from its GitHub issue.</summary>
    private string? SpecFolder(FactorySpec spec)
    {
        if (spec.Folder is not null)
            return spec.Folder;
        var specs = _tickets.Full("specs");
        if (!Directory.Exists(specs))
            return null;
        foreach (var folder in Directory.EnumerateDirectories(specs))
        {
            var state = Path.Combine(folder, "published.json");
            if (File.Exists(state) && (JsonNode.Parse(PyFile.Read(state)) as JsonObject)?["spec"]?["url"] is { } url
                && PyJsonText.Str(url) == spec.Ref)
                return Path.GetRelativePath(git.Directory, folder);
        }
        return null;
    }

    private static JsonObject? GitHubIssue(string reference) =>
        FactoryTickets.GitHubUrl().Match(reference) is { Success: true } m
            ? new JsonObject { ["repo"] = $"{m.Groups[1].Value}/{m.Groups[2].Value}", ["number"] = (long)PyText.Integer(m.Groups[3].Value), ["url"] = reference }
            : null;

    /// <summary><c>spec_sources</c>: the <c>sources</c> of the spec's yaml, with the URL of an ADO item from <c>source.md</c>.</summary>
    private JsonArray SpecSources(string specRaw, string? folder)
    {
        var urls = new Dictionary<string, string>(StringComparer.Ordinal);
        if (folder is not null && File.Exists(_tickets.Full(Path.Combine(folder, "source.md"))))
            foreach (Match m in SourceUrl().Matches(PyFile.Read(_tickets.Full(Path.Combine(folder, "source.md")))))
                urls[m.Groups[1].Value] = m.Groups[2].Value;
        var output = new JsonArray();
        if (FlatYaml.First(specRaw).GetValueOrDefault("sources") is not List<string> lines)
            return output;
        foreach (var line in lines)
        {
            if (SourceLine().Match(line) is not { Success: true } m)
                continue;
            var ado = m.Groups[2].Success ? m.Groups[2].Value : null;
            output.Add(new JsonObject
            {
                ["ref"] = m.Groups[1].Value, ["kind"] = ado is null ? "github" : "ado",
                ["id"] = ado is null ? null : (long)PyText.Integer(ado),
                ["role"] = m.Groups[3].Value.ToLowerInvariant(), ["title"] = PyText.Strip(m.Groups[4].Value),
                ["url"] = ado is null ? m.Groups[1].Value : urls.GetValueOrDefault(ado),
            });
        }
        return output;
    }

    /// <summary><c>heading</c>: the body of a <c>### &lt;name&gt;</c> section of a ticket.</summary>
    internal static string? Heading(string text, string name)
    {
        // \z: Python's \Z is the very end of the text, .NET's \Z also matches before a final newline.
        var m = Regex.Match(text, $@"^###\s+{Regex.Escape(name)}\s*$(.*?)(?=^#{{1,3}}\s|\z)",
            RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant);
        return m.Success ? PyText.Strip(m.Groups[1].Value) : null;
    }

    /// <summary><c>job_files</c>: the job files of a job folder, in the order the factory wrote them.</summary>
    private static List<string> JobFiles(string folder)
    {
        var files = new[] { "spec.md", "build.md" }.Where(f => File.Exists(Path.Combine(folder, f))).ToList();
        if (Directory.Exists(folder))
        {
            var rounds = Directory.EnumerateDirectories(folder, "round-*").Select(d => Path.GetFileName(d)!)
                .OrderBy(name => name.Split('-')[1] is { Length: > 0 } n && n.All(char.IsDigit) ? (int)PyText.Integer(n) : 0);
            foreach (var round in rounds)
                files.AddRange(Directory.EnumerateFiles(Path.Combine(folder, round), "review-*.md").Select(f => Path.GetFileName(f)!)
                    .Order(FactoryTickets.PathOrder).Select(f => $"{round}/{f}"));
        }
        if (File.Exists(Path.Combine(folder, "decision.md")))
            files.Add("decision.md");
        return files;
    }

    /// <summary><c>describe</c>: one ticket of the JSON, its copy and its spec's copy written to the work folder.</summary>
    private async Task<JsonObject> DescribeAsync(FactoryTicket ticket, string reference, BranchJob? job, string found, HashSet<string> onBranch,
        string folder, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        var stem = $"{ticket.Spec.Slug}-{ticket.Id}";
        var ticketCopy = Path.Combine(folder, $"{stem}-ticket.md");
        var specCopy = Path.Combine(folder, $"{ticket.Spec.Slug}-spec.md");
        PyFile.Write(ticketCopy, ticket.Raw);
        PyFile.Write(specCopy, ticket.Spec.Raw);
        JsonNode siblings;
        try
        {
            var others = await _tickets.TicketsOfAsync(ticket.Spec, cancellationToken).ConfigureAwait(false);
            siblings = new JsonArray([.. others.Where(t => t.Id != ticket.Id).Select(t => (JsonNode)new JsonObject
            {
                ["id"] = t.Id, ["title"] = t.Title, ["ref"] = t.Ref, ["human"] = t.Human, ["state"] = t.State,
                ["on_branch"] = onBranch.Contains(t.Subject),
            })]);
        }
        catch (TicketLoadException e)
        {
            siblings = new JsonArray(new JsonObject { ["error"] = e.Message });
        }
        JsonObject? jobJson = null;
        if (job is not null)
        {
            var jobFolder = Path.Combine(paths.JobsFolder, job.Id);
            var files = new JsonObject();
            foreach (var file in JobFiles(jobFolder))
                files[file] = Posix(Path.GetFullPath(Path.Combine(jobFolder, file)));
            jobJson = new JsonObject
            {
                ["id"] = job.Id, ["stage"] = job.Stage, ["branch"] = job.Branch, ["rounds"] = job.Rounds.DeepClone(),
                ["pr"] = job.PullRequest?.DeepClone(), ["files"] = files,
            };
        }
        return new JsonObject
        {
            ["id"] = ticket.Id, ["key"] = ticket.Key, ["title"] = ticket.Title, ["subject"] = ticket.Subject, ["ref"] = reference,
            ["github"] = GitHubIssue(reference), ["found_by"] = found, ["human"] = ticket.Human, ["state"] = ticket.State,
            ["done_when"] = Heading(ticket.Raw, "Done when"), ["how_to_check"] = Heading(ticket.Raw, "How to check"),
            ["out_of_scope"] = Heading(ticket.Raw, "Out of scope"),
            ["spec"] = new JsonObject
            {
                ["ref"] = ticket.Spec.Ref, ["title"] = ticket.Spec.Title, ["slug"] = ticket.Spec.Slug,
                ["sources"] = SpecSources(ticket.Spec.Raw, SpecFolder(ticket.Spec)), ["other_tickets"] = siblings,
            },
            ["copies"] = new JsonObject { ["ticket"] = Posix(ticketCopy), ["spec"] = Posix(specCopy) },
            ["job"] = jobJson,
        };
    }

    // --- host ----------------------------------------------------------------------------------------------------------

    /// <summary><c>open_pr</c>: the open PR of these two branches, with its draft flag and description.</summary>
    private async Task<OpenPullRequest?> OpenPullRequestAsync(RemoteRepository host, string source, string destination, CancellationToken cancellationToken) =>
        host.Kind == HostKind.GitHub
            ? await github.OpenPullRequestAsync($"{host.Owner}/{host.Name}", source, destination, cancellationToken).ConfigureAwait(false)
            : await azure.OpenPullRequestAsync(host, source, destination, cancellationToken).ConfigureAwait(false);

    private static JsonObject PullRequestJson(OpenPullRequest pr) =>
        new() { ["number"] = pr.Number, ["url"] = pr.Url, ["draft"] = pr.Draft, ["title"] = pr.Title, ["body"] = pr.Body };

    // --- commands ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>collect</c>: the facts of the branch, written to <c>context.json</c> in the work folder with a copy of each ticket and
    /// spec; the JSON printed is the same, with <c>context_file</c> and the open PR's description replaced by its length.
    /// </summary>
    public async Task<JsonObject> CollectAsync(string source, string destination, CancellationToken cancellationToken)
    {
        var host = await HostAsync(cancellationToken).ConfigureAwait(false);
        var refs = await BranchesAsync(source, destination, cancellationToken).ConfigureAwait(false);
        var (found, preview) = await EnsureWorkAsync(source, destination, refs, cancellationToken).ConfigureAwait(false);

        var folder = await WorkFolderAsync(source, cancellationToken).ConfigureAwait(false);
        var jobs = await sources.Jobs.ReadAsync(cancellationToken).ConfigureAwait(false);
        var local = LocalTickets();
        var known = jobs.Jobs.Select(j => j.Subject).Concat(local.Keys).ToHashSet(StringComparer.Ordinal);
        // A factory/<job-id> branch is that job's ticket, whatever its commit subjects became.
        var branchJob = jobs.Jobs.FirstOrDefault(j => j.Branch == source);
        var bySubject = new List<(string Subject, List<Commit> Commits)>();
        void Add(string subject, Commit? commit)
        {
            var index = bySubject.FindIndex(s => s.Subject == subject);
            if (index < 0)
                bySubject.Add((subject, commit is null ? [] : [commit]));
            else if (commit is not null)
                bySubject[index].Commits.Add(commit);
        }
        if (branchJob is not null)
            Add(branchJob.Subject, null);
        foreach (var commit in found)
        {
            var readings = FactorySubjects(commit.Subject);
            if (readings.Count > 0)
                Add(readings.FirstOrDefault(known.Contains) ?? readings[0], commit);
            else if (branchJob is not null)
                Add(branchJob.Subject, commit);
        }

        var tickets = new List<JsonObject>();
        var unresolved = new JsonArray();
        var onBranch = bySubject.Select(s => s.Subject).ToHashSet(StringComparer.Ordinal);
        foreach (var (subject, commits) in bySubject)
        {
            var shorts = new JsonArray([.. commits.Select(c => (JsonNode)c.Short)]);
            JsonObject Unresolved(string reason) => new() { ["subject"] = subject, ["reason"] = reason, ["commits"] = shorts.DeepClone() };
            var lookup = FindTicket(subject, jobs, local);
            if (lookup.Load is null)
            {
                unresolved.Add(Unresolved(lookup.How));
                continue;
            }
            FactoryTicket ticket;
            try
            {
                ticket = await _tickets.LoadTicketAsync(lookup.Load, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is TicketLoadException or IOException or System.Text.DecoderFallbackException)
            {
                unresolved.Add(Unresolved($"{lookup.Ref}: {e.Message}"));
                continue;
            }
            if (ticket.Subject != subject)
            {
                unresolved.Add(Unresolved($"{lookup.Ref} has the subject '{ticket.Subject}'"));
                continue;
            }
            var entry = await DescribeAsync(ticket, lookup.Ref!, lookup.Job, lookup.How, onBranch, folder, cancellationToken).ConfigureAwait(false);
            entry["commits"] = shorts;
            tickets.Add(entry);
        }

        var inDestination = (await git.SubjectsAsync(refs.Base, cancellationToken).ConfigureAwait(false)).Split('\n')
            .Where(line => line.Length > 0).SelectMany(FactorySubjects).ToHashSet(StringComparer.Ordinal);
        foreach (var ticket in tickets)
            ticket["in_destination"] = inDestination.Contains(PyJsonText.Str(ticket["subject"]));
        var claimed = tickets.SelectMany(t => t["commits"]!.AsArray().Select(PyJsonText.Str)).ToHashSet(StringComparer.Ordinal);
        var scope = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ticket in tickets)
            foreach (var item in ticket["spec"]!["sources"]!.AsArray())
                if (PyJsonText.Str(item!["kind"]) == "ado" && PyJsonText.Str(item["role"]) == "scope" && seen.Add(PyJsonText.Str(item["id"])))
                    scope.Add(item.DeepClone());
        var pr = await OpenPullRequestAsync(host, source, destination, cancellationToken).ConfigureAwait(false);
        var context = new JsonObject
        {
            ["host"] = HostJson(host), ["branches"] = refs.Json, ["commits"] = new JsonArray([.. found.Select(c => (JsonNode)c.Json())]),
            ["commits_without_ticket"] = new JsonArray([.. found.Where(c => !claimed.Contains(c.Short)).Select(c => (JsonNode)c.Json())]),
            ["tickets"] = new JsonArray([.. tickets]), ["unresolved"] = unresolved, ["ado_scope"] = scope,
            ["diff"] = await DiffAsync(refs.Base, refs.Head, cancellationToken).ConfigureAwait(false), ["conflicts"] = preview.Conflicts,
            ["open_pr"] = pr is null ? null : PullRequestJson(pr), ["work_folder"] = Posix(folder),
            ["body_file"] = Posix(Path.Combine(folder, "body.md")),
            ["description_max"] = host.Kind == HostKind.AzureDevOps ? DescriptionMax : null,
        };
        Directory.CreateDirectory(folder);
        PyFile.Write(Path.Combine(folder, "context.json"), PyJsonText.Dumps(context, ensureAscii: false) + "\n");
        context["context_file"] = Posix(Path.Combine(folder, "context.json"));
        if (pr is not null)
        {
            var shown = PullRequestJson(pr);
            shown.Remove("body");
            shown["body_chars"] = pr.Body.EnumerateRunes().Count();
            context["open_pr"] = shown;
        }
        return context;
    }

    /// <summary>
    /// <c>open</c>: pushes the source branch (never the destination, never with force), then opens the draft PR, or updates
    /// the title and description of the open PR of the same two branches; on Azure DevOps, links the scope work items of
    /// <c>context.json</c>. With <paramref name="dryRun"/>, says what it would run and changes nothing.
    /// </summary>
    public async Task<JsonObject> OpenAsync(string source, string destination, string title, string bodyFile, bool dryRun,
        CancellationToken cancellationToken)
    {
        var host = await HostAsync(cancellationToken).ConfigureAwait(false);
        var refs = await BranchesAsync(source, destination, cancellationToken).ConfigureAwait(false);
        await EnsureWorkAsync(source, destination, refs, cancellationToken).ConfigureAwait(false);
        var body = PyFile.Read(Path.Combine(git.Directory, bodyFile));
        if (PyText.Strip(title).Length == 0 || PyText.Strip(body).Length == 0)
            throw new BranchToPrException("empty title or description");
        var chars = body.EnumerateRunes().Count();
        if (host.Kind == HostKind.AzureDevOps && chars > DescriptionMax)
            throw new BranchToPrException($"the description has {chars} characters, Azure DevOps keeps {DescriptionMax}: shorten it",
                extra: new JsonObject { ["chars"] = chars });
        var contextFile = Path.Combine(await WorkFolderAsync(source, cancellationToken).ConfigureAwait(false), "context.json");
        var workItems = new List<string>();
        if (host.Kind == HostKind.AzureDevOps && File.Exists(contextFile)
            && (JsonNode.Parse(PyFile.Read(contextFile)) as JsonObject)?["ado_scope"] is JsonArray scope)
            workItems = [.. scope.Select(item => PyJsonText.Str(item!["id"]))];

        string[]? push = refs.Push ? ["git", "push", "-u", "origin", $"{source}:{source}"] : null;
        var existing = await OpenPullRequestAsync(host, source, destination, cancellationToken).ConfigureAwait(false);
        if (dryRun)
            return new JsonObject
            {
                ["dry_run"] = true, ["host"] = Kind(host), ["push"] = push is null ? null : Strings(push),
                ["pr"] = Strings(existing is null ? CreateCommand(host, source, destination, title, bodyFile) : UpdateCommand(host, existing.Number, title, bodyFile)),
                ["update"] = existing is not null, ["work_items"] = Strings(workItems),
            };

        if (push is not null)
        {
            var pushed = await git.PushBranchAsync(source, cancellationToken).ConfigureAwait(false);
            if (!pushed.Succeeded)
            {
                var detail = pushed.Result.Stderr.Trim() is { Length: > 0 } stderr ? stderr : pushed.Result.Stdout.Trim();
                throw new BranchToPrException($"push of {source} rejected: {detail}");
            }
        }
        PullRequestRef pr;
        var workFolder = Path.GetDirectoryName(contextFile)!;
        if (existing is not null)
        {
            if (host.Kind == HostKind.GitHub)
                await github.UpdatePullRequestAsync($"{host.Owner}/{host.Name}", existing.Number, title, body, cancellationToken).ConfigureAwait(false);
            else
                await azure.UpdatePullRequestAsync(host, existing.Number, title, body, workFolder, cancellationToken).ConfigureAwait(false);
            pr = new PullRequestRef(existing.Number, existing.Url);
        }
        else
            pr = host.Kind == HostKind.GitHub
                ? await github.CreateDraftPullRequestAsync($"{host.Owner}/{host.Name}", destination, source, title, body, cancellationToken).ConfigureAwait(false)
                : await azure.CreateDraftPullRequestAsync(host, destination, source, title, body, workFolder, cancellationToken).ConfigureAwait(false);
        var linked = new List<string>();
        string? linkError = null;
        if (workItems.Count > 0)
        {
            try
            {
                await azure.LinkWorkItemsAsync(host, pr.Number, [.. workItems.Select(id => int.Parse(id, System.Globalization.CultureInfo.InvariantCulture))],
                    cancellationToken).ConfigureAwait(false);
                linked = workItems;
            }
            catch (CliFailureException e)
            {
                // The PR exists: a human links the work items.
                linkError = e.Message;
            }
        }
        return new JsonObject
        {
            ["host"] = Kind(host), ["pr"] = new JsonObject { ["number"] = pr.Number, ["url"] = pr.Url }, ["updated"] = existing is not null,
            ["draft"] = existing is not null ? existing.Draft : true, ["pushed"] = push is null ? null : source,
            ["work_items_linked"] = Strings(linked), ["work_items_error"] = linkError,
        };
    }

    private static string Kind(RemoteRepository host) => host.Kind == HostKind.GitHub ? "github" : "ado";

    private static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode)v)]);

    private static string[] Az(RemoteRepository host, params string[] arguments) =>
        ["az", "repos", "pr", .. arguments, "--organization", $"https://dev.azure.com/{host.Owner}", "-o", "json"];

    /// <summary><c>Host.create_cmd</c>: the command that opens the draft PR, as the dry run shows it.</summary>
    private static string[] CreateCommand(RemoteRepository host, string branch, string baseBranch, string title, string bodyFile) =>
        host.Kind == HostKind.GitHub
            ? ["gh", "pr", "create", "-R", $"{host.Owner}/{host.Name}", "--draft", "--base", baseBranch, "--head", branch, "--title", title,
               "--body-file", bodyFile]
            : Az(host, "create", "--draft", "true", "--project", host.Project!, "--repository", host.Name, "--source-branch", branch,
                "--target-branch", baseBranch, "--title", title, "--description", $"@{bodyFile}");

    /// <summary><c>Host.update_cmd</c>: the command that updates the open PR, as the dry run shows it.</summary>
    private static string[] UpdateCommand(RemoteRepository host, int number, string title, string bodyFile) =>
        host.Kind == HostKind.GitHub
            ? ["gh", "pr", "edit", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "-R", $"{host.Owner}/{host.Name}",
               "--title", title, "--body-file", bodyFile]
            : Az(host, "update", "--id", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--title", title,
                "--description", $"@{bodyFile}");

    /// <summary>
    /// <c>main</c> of the script: not in a git repository is an error; the JSON of the command, or <c>{"error": …}</c>, on
    /// stdout, indented and with non-ASCII characters as they are, as <c>json.dumps(…, ensure_ascii=False)</c> prints them.
    /// </summary>
    public static async Task<int> RunAsync(Func<BranchToPr, Task<JsonObject>> command, BranchToPr branchToPr, TextWriter output,
        CancellationToken cancellationToken)
    {
        JsonObject result;
        int code;
        try
        {
            if (!await branchToPr.IsRepositoryAsync(cancellationToken).ConfigureAwait(false))
                throw new BranchToPrException("not a git repository: run from the root of the code repository");
            result = await command(branchToPr).ConfigureAwait(false);
            code = Ok;
        }
        catch (Exception e) when (Failure(e) is var (message, failureCode, extra))
        {
            result = new JsonObject { ["error"] = message };
            foreach (var (name, value) in extra)
                result[name] = value?.DeepClone();
            code = failureCode;
        }
        await output.WriteLineAsync(PyJsonText.Dumps(result, ensureAscii: false).Replace("\n", Environment.NewLine)).ConfigureAwait(false);
        return code;
    }

    private Task<bool> IsRepositoryAsync(CancellationToken cancellationToken) => git.IsRepositoryAsync(cancellationToken);

    // What the script turned into {"error": …}: its own errors, and the failures of git, gh, az and files.
    private static (string Message, int Code, JsonObject Extra)? Failure(Exception e) => e switch
    {
        BranchToPrException b => (b.Message, b.Code, b.Extra),
        GitCommandException or CliFailureException or ProcessStartException or ArgumentException or IOException or UnauthorizedAccessException
            or JsonException or System.Text.DecoderFallbackException or TicketLoadException => (e.Message, Error, []),
        _ => null,
    };
}
