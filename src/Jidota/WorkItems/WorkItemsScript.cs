using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Jidota.Hosts;
using Jidota.Spec;

namespace Jidota.WorkItems;

/// <summary>
/// An error of <c>target</c> or <c>check</c> (<c>FactoryError</c> of the script): printed as <c>{"error": …}</c> with its
/// <see cref="Extra"/> fields, exit <see cref="Code"/> — 1, or 3 when the plan breaks a rule (<c>PlanInvalid</c>).
/// </summary>
internal sealed class WorkItemsException(string message, int code = WorkItemsScript.Error, PyDict? extra = null) : Exception(message)
{
    public int Code { get; } = code;

    public PyDict Extra { get; } = extra ?? new PyDict();
}

/// <summary>
/// <c>jidota workitems target | check | create</c>, ported from <c>workitems.py</c> of the workitems skill (tickets 40, 41): the same
/// arguments, the same files in <c>.git/workitems/&lt;document&gt;/</c>, the same JSON on stdout and the same exit codes —
/// 0 ok, 1 error, 3 the plan breaks a rule (Invariant 12; <c>skills/workitems/SKILL.md</c> routes on them). The script
/// imported <c>factory.py</c> for git and the origin patterns; this uses the working-copy git and the Azure DevOps host.
/// </summary>
/// <remarks>
/// <c>target</c> reads the Azure DevOps project — process, work item types, the fields of each type with their allowed
/// values, area and iteration paths, the backlog items changed in the last 180 days — and writes <c>target.json</c>.
/// <c>check</c> validates the <c>plan.json</c> the session wrote against the rules (<see cref="PlanRules"/>), writes
/// <c>proposal.md</c>, the view the user approves, and records in <c>checked.json</c> the fingerprint of the plan it
/// validated, which <c>create</c> (<c>WorkItemsScript.Create.cs</c>) requires before creating anything.
/// </remarks>
internal sealed partial class WorkItemsScript(WorkingCopyGit git, AzureDevOpsHost azure, TimeProvider time)
{
    public const int Ok = 0;
    public const int Error = 1;
    public const int PlanInvalid = 3;

    private static readonly string[] StoryTypes = ["User Story", "Product Backlog Item", "Issue"];
    private static readonly string[] StoryKinds = ["agile", "scrum", "basic"];

    private static readonly Dictionary<string, Dictionary<string, string?>> LevelTypes = new(StringComparer.Ordinal)
    {
        ["agile"] = new() { ["epic"] = "Epic", ["feature"] = "Feature", ["story"] = "User Story", ["task"] = "Task" },
        ["scrum"] = new() { ["epic"] = "Epic", ["feature"] = "Feature", ["story"] = "Product Backlog Item", ["task"] = "Task" },
        ["basic"] = new() { ["epic"] = "Epic", ["feature"] = null, ["story"] = "Issue", ["task"] = "Task" },
    };

    private const string TagsField = "System.Tags";

    // plan key -> candidate reference names, the first one the type has wins
    private static readonly Dictionary<string, string[]> Fields = new(StringComparer.Ordinal)
    {
        ["priority"] = ["Microsoft.VSTS.Common.Priority"],
        ["value_area"] = ["Microsoft.VSTS.Common.ValueArea"],
        ["acceptance_criteria"] = ["Microsoft.VSTS.Common.AcceptanceCriteria"],
        ["story_points"] = ["Microsoft.VSTS.Scheduling.StoryPoints", "Microsoft.VSTS.Scheduling.Effort"],
        ["risk"] = ["Microsoft.VSTS.Common.Risk"],
    };

    private static readonly HashSet<string> SetByScript = ["System.Title", "System.Description", "System.AreaPath", "System.IterationPath"];

    [GeneratedRegex("[^a-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex Unsafe();

    private string Now() => time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static PyStr Str(string text) => new(text);

    private static PyList List(IEnumerable<PyValue> values) => new([.. values]);

    private static PyList Strings(IEnumerable<string> values) => new([.. values.Select(v => (PyValue)new PyStr(v))]);

    // --- files ---------------------------------------------------------------------------------------------------------

    private string Full(string path) => Path.GetFullPath(Path.Combine(git.Directory, path));

    /// <summary>
    /// <c>work_folder</c>: one folder per source document, <c>workitems/&lt;slug of its name&gt;/</c> of the git directory
    /// shared by the worktrees, so nothing lands in the working tree; <c>.workitems/</c> of the current folder outside git.
    /// </summary>
    private async Task<string> WorkFolderAsync(string document, CancellationToken cancellationToken)
    {
        if (!File.Exists(Full(document)))
            throw new WorkItemsException($"{document}: no such file");
        var slug = Unsafe().Replace(PyPath.Stem(document).ToLowerInvariant(), "-").Trim('-') is { Length: > 0 } s ? s : "document";
        var root = await git.IsRepositoryAsync(cancellationToken).ConfigureAwait(false)
            ? Path.Combine(Full(await git.CommonDirectoryAsync(cancellationToken).ConfigureAwait(false)), "workitems")
            : Path.Combine(Path.GetFullPath(git.Directory), ".workitems");
        var folder = Path.Combine(root, slug);
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary><c>load_json</c>: the file as <c>json.loads</c> reads it; missing or not JSON is an error that says what to do.</summary>
    private static PyValue LoadJson(string path, string what)
    {
        if (!File.Exists(path))
            throw new WorkItemsException($"{path} not found: {what}");
        try
        {
            return PyJsonReader.Loads(PyFile.Read(path));
        }
        catch (PyJsonDecodeException e)
        {
            throw new WorkItemsException($"{path} is not valid JSON: {e.Message}");
        }
    }

    /// <summary><c>write_json</c>: <c>json.dumps(data, indent=2, ensure_ascii=False)</c> and a line break, in text mode.</summary>
    private static void WriteJson(string path, PyValue data) => PyFile.Write(path, PyJsonWriter.Dumps(data) + "\n");

    // az's standard output, parsed as az() of the script did: None when blank.
    private static PyValue Json(string stdout) => PyText.Strip(stdout).Length == 0 ? PyValue.None : PyJsonReader.Loads(stdout.Replace("\r\n", "\n"));

    // --- target --------------------------------------------------------------------------------------------------------

    /// <summary><c>org_project</c>: the arguments when both are given, else what the <c>origin</c> remote names.</summary>
    private async Task<(string Org, string Project, string FoundFrom)> OrgProjectAsync(string? org, string? project, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(org) && !string.IsNullOrEmpty(project))
            return (org, project, "arguments");
        var url = await git.IsRepositoryAsync(cancellationToken).ConfigureAwait(false)
            ? await git.OriginUrlAsync(cancellationToken).ConfigureAwait(false)
            : "";
        if (RemoteRepository.AzureDevOpsParts(url) is var (o, p, _))
            return (string.IsNullOrEmpty(org) ? o : org, string.IsNullOrEmpty(project) ? p : project, "origin");
        var extra = new PyDict { ["origin"] = url.Length > 0 ? Str(url) : PyValue.None };
        throw new WorkItemsException("no Azure DevOps project known: origin is not an Azure DevOps repository, pass --org and --project", extra: extra);
    }

    private static List<PyValue> NodePaths(PyValue node, PyValue? prefix = null)
    {
        var name = PlanRules.Index(node, "name");
        PyValue path = Py.Truthy(prefix) ? Str($"{Py.Str(prefix)}\\{Py.Str(name)}") : name;
        var paths = new List<PyValue> { path };
        var children = PlanRules.Dict(node).Get("children");
        foreach (var child in Py.Truthy(children) ? PlanRules.Iterate(children) : [])
            paths.AddRange(NodePaths(child, path));
        return paths;
    }

    private async Task<PyDict> RecentItemsAsync(string org, string project, IEnumerable<string> types, CancellationToken cancellationToken)
    {
        var names = string.Join(", ", types.Select(t => $"'{t}'"));
        var wiql = "SELECT [System.Id], [System.WorkItemType], [System.Title], [System.State], [System.AreaPath], " +
                   "[System.IterationPath], [System.Tags] FROM WorkItems WHERE [System.TeamProject] = @project " +
                   $"AND [System.WorkItemType] IN ({names}) AND [System.ChangedDate] >= @today - 180 " +
                   "ORDER BY [System.ChangedDate] DESC";
        PyValue rows;
        try
        {
            rows = Json(await azure.QueryAsync(org, project, wiql, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception e) when (e is CliFailureException or ProcessStartException)
        {
            // The backlog is a convention to reuse, not a requirement: target goes on without it, saying why.
            return new PyDict { ["error"] = Str(e.Message), ["items"] = new PyList() };
        }
        var list = Py.Truthy(rows) ? rows : new PyList();
        var all = PlanRules.Iterate(list).ToList();
        var items = new PyList();
        foreach (var row in all.Take(40))
        {
            var f = PlanRules.Dict(PlanRules.Dict(row).Get("fields") ?? new PyDict());
            items.Items.Add(new PyDict
            {
                ["id"] = PlanRules.Dict(row).Get("id") ?? PyValue.None,
                ["type"] = f.Get("System.WorkItemType") ?? PyValue.None,
                ["title"] = f.Get("System.Title") ?? PyValue.None,
                ["state"] = f.Get("System.State") ?? PyValue.None,
                ["area"] = f.Get("System.AreaPath") ?? PyValue.None,
                ["iteration"] = f.Get("System.IterationPath") ?? PyValue.None,
                ["tags"] = f.Get(TagsField) ?? PyValue.None,
            });
        }
        return new PyDict { ["count"] = PyValue.Of(all.Count), ["items"] = items };
    }

    /// <summary><c>target</c>: the facts of the Azure DevOps project, written to <c>target.json</c> and printed.</summary>
    public async Task<PyDict> TargetAsync(string document, string? org, string? project, CancellationToken cancellationToken = default)
    {
        var folder = await WorkFolderAsync(document, cancellationToken).ConfigureAwait(false);
        var (o, p, foundFrom) = await OrgProjectAsync(org, project, cancellationToken).ConfigureAwait(false);
        var process = Json(await azure.ProcessTemplateAsync(o, p, cancellationToken).ConfigureAwait(false));
        var available = Json(await azure.WorkItemTypesAsync(o, p, cancellationToken).ConfigureAwait(false));
        var types = PlanRules.Dict(Py.Truthy(available) ? available : new PyDict()).Get("value") ?? new PyList();
        var names = new PyKeyedDict<bool>();
        foreach (var t in PlanRules.Iterate(types))
            names.Set(PlanRules.Index(t, "name"), true);
        var kindIndex = Array.FindIndex(StoryTypes, t => names.Contains(Str(t)));
        if (kindIndex < 0)
        {
            var sorted = names.Items.Select(n => n.Key).OrderBy(Py.Str, Py.CodePointOrder);
            throw new WorkItemsException($"project {p} has none of the story types ['User Story', 'Product Backlog Item', 'Issue']",
                extra: new PyDict { ["work_item_types"] = List(sorted) });
        }
        var kind = StoryKinds[kindIndex];

        var levels = new PyDict();
        foreach (var level in PlanRules.Levels)
        {
            var wtype = LevelTypes[kind][level];
            if (wtype is null || !names.Contains(Str(wtype)))
            {
                levels[level] = new PyDict { ["type"] = PyValue.None };
                continue;
            }
            var data = Json(await azure.WorkItemTypeFieldsAsync(o, p, wtype, cancellationToken).ConfigureAwait(false));
            var fields = new PyKeyedDict<PyValue>();
            foreach (var f in PlanRules.Iterate(PlanRules.Dict(data).Get("value") ?? new PyList()))
                fields.Set(PlanRules.Index(f, "referenceName"), f);
            var mapped = new PyDict();
            var missing = new List<string>();
            foreach (var key in PlanRules.KeysOf(level))
            {
                var reference = Fields[key].FirstOrDefault(r => fields.Contains(Str(r)));
                if (reference is not null)
                {
                    fields.TryGet(Str(reference), out var field);
                    var allowed = PlanRules.Dict(field).Get("allowedValues");
                    mapped[key] = new PyDict { ["ref"] = Str(reference), ["allowed"] = Py.Truthy(allowed) ? allowed! : PyValue.None };
                }
                else
                    missing.Add(key);
            }
            var ours = SetByScript.Concat(mapped.Items.Select(m => Py.Str(PlanRules.Index(m.Value, "ref")))).ToHashSet(StringComparer.Ordinal);
            var required = fields.Items
                .Where(f => Py.Truthy(PlanRules.Dict(f.Value).Get("alwaysRequired")))
                .Select(f => f.Key is PyStr s ? s.Value : throw new PyShapeException($"'{Py.TypeName(f.Key)}' object has no attribute 'startswith'"))
                .Where(r => !ours.Contains(r) && !r.StartsWith("System.", StringComparison.Ordinal))
                .Order(Py.CodePointOrder);
            levels[level] = new PyDict
            {
                ["type"] = Str(wtype), ["fields"] = mapped, ["missing"] = Strings(missing), ["required_unhandled"] = Strings(required),
            };
        }

        var areas = Json(await azure.AreasAsync(o, p, cancellationToken).ConfigureAwait(false));
        var iterations = Json(await azure.IterationsAsync(o, p, cancellationToken).ConfigureAwait(false));
        var backlogTypes = levels.Items.Select(l => PlanRules.Index(l.Value, "type"))
            .Where(t => Py.Truthy(t) && !Py.Eq(t, Str("Task"))).Select(Py.Str);
        var output = new PyDict
        {
            ["document"] = Str(PyPath.AsPosix(document)),
            ["org"] = Str(o),
            ["project"] = Str(p),
            ["found_from"] = Str(foundFrom),
            ["process"] = process,
            ["process_kind"] = Str(kind),
            ["levels"] = levels,
            ["areas"] = Py.Truthy(areas) ? List(NodePaths(areas)) : Strings([p]),
            ["iterations"] = Py.Truthy(iterations) ? List(NodePaths(iterations)) : Strings([p]),
            ["recent"] = await RecentItemsAsync(o, p, backlogTypes, cancellationToken).ConfigureAwait(false),
            ["work_folder"] = Str(PyPath.Posix(folder)),
            ["plan_file"] = Str(PyPath.Posix(Path.Combine(folder, "plan.json"))),
            ["read_at"] = Str(Now()),
        };
        WriteJson(Path.Combine(folder, "target.json"), output);
        return output;
    }

    // --- check ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>fingerprint</c>: SHA-256 of <c>plan.json</c> then <c>target.json</c>, their bytes as on disk; <c>create</c> refuses
    /// a plan whose fingerprint is not the one of its last clean check.
    /// </summary>
    public static string Fingerprint(params string[] paths)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var path in paths)
            sha.AppendData(File.ReadAllBytes(path));
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    /// <summary><c>check</c>: validate <c>plan.json</c>, then write <c>proposal.md</c> and the fingerprint of what was validated.</summary>
    public async Task<PyDict> CheckAsync(string document, string? sample, CancellationToken cancellationToken = default)
    {
        var folder = await WorkFolderAsync(document, cancellationToken).ConfigureAwait(false);
        var targetFile = Path.Combine(folder, "target.json");
        var planFile = Path.Combine(folder, "plan.json");
        var tgt = LoadJson(targetFile, "run `target` first");
        var plan = LoadJson(planFile, $"write the plan to {PyPath.Posix(planFile)}");
        var repo = await Repo.ReadAsync(git, cancellationToken).ConfigureAwait(false);
        List<string> errors, warnings;
        PlanRules.Shape shape;
        try
        {
            (errors, warnings, shape) = PlanRules.Validate(plan, tgt, repo);
        }
        catch (PlanRules.NoItemsException e)
        {
            // Raised inside validate: checked.json is left as it is, as the script leaves it.
            throw new WorkItemsException(e.Message, PlanInvalid, new PyDict { ["errors"] = Strings([e.Message]) });
        }
        if (!repo.Ok)
            warnings.Add("not a git repository: no file:line reference was verified");
        if (!string.IsNullOrEmpty(sample) && !shape.ByKey.Contains(Str(sample)))
            errors.Add($"--sample {sample}: no such key");
        var checkedFile = Path.Combine(folder, "checked.json");
        if (errors.Count > 0)
        {
            File.Delete(checkedFile);
            throw new WorkItemsException($"{errors.Count} rule(s) broken in plan.json", PlanInvalid,
                new PyDict { ["errors"] = Strings(errors), ["warnings"] = Strings(warnings) });
        }
        var tgtDict = PlanRules.Dict(tgt);
        var sums = Proposal.Totals(shape.ByKey, tgtDict);
        var proposalFile = Path.Combine(folder, "proposal.md");
        PyFile.Write(proposalFile, Proposal.Write(PlanRules.Dict(plan), tgtDict, shape, sums, sample));
        WriteJson(checkedFile, new PyDict { ["fingerprint"] = Str(Fingerprint(planFile, targetFile)), ["at"] = Str(Now()) });
        var output = new PyDict { ["ok"] = PyValue.Of(true), ["warnings"] = Strings(warnings) };
        foreach (var (key, value) in sums.Items)
            output[key] = value;
        output["dependencies"] = PyValue.Of(shape.Edges.Count);
        output["proposal_file"] = Str(PyPath.Posix(proposalFile));
        output["plan_file"] = Str(PyPath.Posix(planFile));
        return output;
    }

    // --- main ----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>main</c> of the script: the JSON of the command, or <c>{"error": …}</c> with the extra fields of the error, on
    /// stdout, indented and with non-ASCII characters as they are; the exit code of the error.
    /// </summary>
    public static async Task<int> RunAsync(Func<WorkItemsScript, Task<PyDict>> command, WorkItemsScript script, TextWriter output)
    {
        PyDict result;
        int code;
        try
        {
            result = await command(script).ConfigureAwait(false);
            code = Ok;
        }
        catch (Exception e) when (Failure(e) is var (message, failureCode, extra))
        {
            result = new PyDict { ["error"] = Str(message) };
            foreach (var (name, value) in extra.Items)
                result[name] = value;
            code = failureCode;
        }
        await output.WriteLineAsync(PyJsonWriter.Dumps(result).Replace("\n", Environment.NewLine)).ConfigureAwait(false);
        return code;
    }

    // What the script turned into {"error": …} — its own errors and the failures of git and az — and where it stopped on a
    // Python error (a plan, target or answer of another shape, a file that cannot be read), which exits 1 too.
    private static (string Message, int Code, PyDict Extra)? Failure(Exception e) => e switch
    {
        WorkItemsException w => (w.Message, w.Code, w.Extra),
        PyShapeException or PyJsonDecodeException or GitCommandException or CliFailureException or ProcessStartException or ArgumentException
            or IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException or System.Text.EncoderFallbackException
            => (e.Message, Error, new PyDict()),
        _ => null,
    };
}
