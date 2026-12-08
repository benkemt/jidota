using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jidota.Hosts;

namespace Jidota.Spec;

/// <summary>The spec folder cannot be published as it is (<c>InvalidFolder</c> of <c>publish_github.py</c>): exit 2.</summary>
internal sealed class InvalidSpecFolderException(string message) : Exception(message);

/// <summary>A GitHub or CLI error, or a destination refused (<c>PublishError</c> of <c>publish_github.py</c>): exit 1.</summary>
internal sealed class PublishException(string message) : Exception(message);

/// <summary>
/// The markdown rules of <c>publish_github.py</c> (ticket 38), on text whose line endings are <c>\n</c> (<see cref="PyFile"/>):
/// the title is the first <c># </c> line, the fields are in the first <c>```yaml</c> block.
/// </summary>
internal static partial class SpecMarkdown
{
    [GeneratedRegex(@"(```ya?ml\s*\n)(.*?)(```)", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex YamlBlock();

    [GeneratedRegex(@"^#\s+(.+)\n?", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex H1();

    [GeneratedRegex(@"^T\d+\s*[—–-]\s*", RegexOptions.CultureInvariant)]
    private static partial Regex TicketPrefix();

    [GeneratedRegex(@"^\s*-\s*(.+?)\s*\(scope\)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex Scope();

    [GeneratedRegex(@"ADO\s*#(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AdoReference();

    [GeneratedRegex(@"(?:issues/|#)(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex GitHubReference();

    /// <summary><c>title_of</c>: the text of the first <c># </c> line.</summary>
    public static string Title(string text, string path) =>
        H1().Match(text) is { Success: true } m ? PyText.Strip(m.Groups[1].Value) : throw new InvalidSpecFolderException($"{path}: no '# title' line");

    /// <summary><c>body_of</c>: the file without its H1, which GitHub shows as the title.</summary>
    public static string Body(string text) => H1().Replace(text, "", 1).TrimStart('\n');

    /// <summary>The title of a ticket's issue: without its <c>T&lt;n&gt; — </c>.</summary>
    public static string TicketTitle(string text, string path) => TicketPrefix().Replace(Title(text, path), "", 1);

    /// <summary><c>set_yaml_field</c>: <c>name: value</c> in the first yaml block, replacing its line or appended to the block.</summary>
    public static string SetField(string text, string name, string value)
    {
        var block = YamlBlock().Match(text);
        if (!block.Success)
            throw new InvalidSpecFolderException($"no yaml block to set '{name}'");
        var content = block.Groups[2].Value;
        var line = $"{name}: {value}";
        var field = new Regex($"^{Regex.Escape(name)}:.*$", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        // A match evaluator, as the script's lambda: the value is never read as a replacement pattern ($1…).
        content = field.IsMatch(content) ? field.Replace(content, _ => line, 1) : content.TrimEnd('\n') + $"\n{line}\n";
        var group = block.Groups[2];
        return text[..group.Index] + content + text[(group.Index + group.Length)..];
    }

    /// <summary><c>yaml_field</c>: the value of <c>name:</c> in the first yaml block, or <c>null</c>.</summary>
    public static string? Field(string text, string name)
    {
        var block = YamlBlock().Match(text);
        if (!block.Success)
            return null;
        var field = Regex.Match(block.Groups[2].Value, $@"^{Regex.Escape(name)}:\s*(.+)$", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        return field.Success ? PyText.Strip(field.Groups[1].Value) : null;
    }

    /// <summary>
    /// <c>spec_issue_title</c>: <c>Spec ADO #1084, #1086 — &lt;title&gt;</c>, every <c>(scope)</c> item of the spec's yaml block,
    /// grouped by tracker in the order they first appear. A spec with no scope item cannot be published (exit 2).
    /// </summary>
    public static string SpecIssueTitle(string spec, string path)
    {
        var groups = new List<(string Tracker, List<string> Refs)>();
        void Add(string tracker, string reference)
        {
            var index = groups.FindIndex(g => g.Tracker == tracker);
            if (index < 0)
                groups.Add((tracker, [reference]));
            else
                groups[index].Refs.Add(reference);
        }

        var block = YamlBlock().Match(spec);
        foreach (Match scope in Scope().Matches(block.Success ? block.Groups[2].Value : ""))
        {
            var reference = scope.Groups[1].Value;
            if (AdoReference().Match(reference) is { Success: true } ado)
                Add("ADO", $"#{ado.Groups[1].Value}");
            else if (GitHubReference().Match(reference) is { Success: true } github)
                Add("GitHub", $"#{github.Groups[1].Value}");
            else
                Add("", reference);
        }
        if (groups.Count == 0)
            throw new InvalidSpecFolderException($"{path}: no '(scope)' item in sources");
        var refs = string.Join("; ", groups.Select(g => PyText.Strip($"{g.Tracker} {string.Join(", ", g.Refs)}")));
        return $"Spec {refs} — {Title(spec, path)}";
    }
}

/// <summary>
/// Text files as Python's <c>read_text</c> / <c>write_text</c> handle them in <c>publish_github.py</c>: strict UTF-8 (a BOM is
/// kept as a character, as <c>encoding="utf-8"</c> keeps it), <c>\r\n</c> and <c>\r</c> read as <c>\n</c>, and <c>\n</c>
/// written as the OS line separator.
/// </summary>
internal static class PyFile
{
    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static string Read(string path) => Strict.GetString(File.ReadAllBytes(path)).Replace("\r\n", "\n").Replace('\r', '\n');

    public static void Write(string path, string text) => File.WriteAllBytes(path, Strict.GetBytes(text.Replace("\n", Environment.NewLine)));
}

/// <summary>
/// <c>published.json</c>: every issue created, recorded as soon as it is, so that a second run after a partial failure creates
/// only what is missing. Kept as the JSON tree the script keeps (its keys in their order, any other key untouched) and
/// written as <c>json.dumps(state, indent=2)</c> writes it.
/// </summary>
internal sealed class PublishState(string path, JsonObject state)
{
    public JsonObject Root { get; } = state;

    public static PublishState Load(string path) =>
        new(path, File.Exists(path)
            ? JsonNode.Parse(PyFile.Read(path)) as JsonObject ?? throw new PublishException($"{path}: not a JSON object")
            : []);

    public void Save() => PyFile.Write(path, PyJsonText.Dumps(Root) + "\n");
}

/// <summary>What the script does with a JSON value read back from <c>published.json</c>: its truth, and <c>str()</c> of it.</summary>
internal static class PyJsonText
{
    public static bool Truthy(JsonNode? node) => node switch
    {
        null => false,
        JsonObject o => o.Count > 0,
        JsonArray a => a.Count > 0,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>().Length > 0,
        JsonValue v when v.GetValueKind() == JsonValueKind.True => true,
        JsonValue v when v.GetValueKind() == JsonValueKind.False => false,
        _ => node.ToJsonString() is not ("0" or "0.0" or "-0" or "-0.0"),
    };

    /// <summary><c>str(value)</c> in an f-string.</summary>
    public static string Str(JsonNode? node) => node switch
    {
        null => "None",
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        JsonValue v when v.GetValueKind() == JsonValueKind.True => "True",
        JsonValue v when v.GetValueKind() == JsonValueKind.False => "False",
        _ => node.ToJsonString(),
    };

    /// <summary>A string, where the script joins or concatenates the value (a <c>TypeError</c> otherwise: exit 1).</summary>
    public static string String(JsonNode? node, string what) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String
            ? v.GetValue<string>()
            : throw new PublishException($"published.json: {what} is not a string");

    /// <summary>
    /// <c>json.dumps(value, indent=2, ensure_ascii=…)</c>: <c>", "</c> / <c>": "</c>, empty containers inline; with
    /// <paramref name="ensureAscii"/> (Python's default) every character outside printable ASCII is escaped, without it
    /// only <c>"</c>, <c>\</c> and the control characters are.
    /// </summary>
    public static string Dumps(JsonNode? node, bool ensureAscii = true)
    {
        var builder = new StringBuilder();
        Write(builder, node, 0, ensureAscii);
        return builder.ToString();
    }

    private static void Write(StringBuilder builder, JsonNode? node, int level, bool ensureAscii)
    {
        switch (node)
        {
            case null:
                builder.Append("null");
                break;
            case JsonObject o when o.Count == 0:
                builder.Append("{}");
                break;
            case JsonArray a when a.Count == 0:
                builder.Append("[]");
                break;
            case JsonObject o:
                builder.Append('{');
                var first = true;
                foreach (var (key, value) in o)
                {
                    builder.Append(first ? "\n" : ",\n").Append(' ', 2 * (level + 1));
                    first = false;
                    String(builder, key, ensureAscii);
                    builder.Append(": ");
                    Write(builder, value, level + 1, ensureAscii);
                }
                builder.Append('\n').Append(' ', 2 * level).Append('}');
                break;
            case JsonArray a:
                builder.Append('[');
                for (var i = 0; i < a.Count; i++)
                {
                    builder.Append(i == 0 ? "\n" : ",\n").Append(' ', 2 * (level + 1));
                    Write(builder, a[i], level + 1, ensureAscii);
                }
                builder.Append('\n').Append(' ', 2 * level).Append(']');
                break;
            case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                String(builder, v.GetValue<string>(), ensureAscii);
                break;
            default:
                builder.Append(node.ToJsonString());
                break;
        }
    }

    // ensure_ascii: only the printable ASCII characters are written as they are; without it, all but the control characters.
    private static void String(StringBuilder builder, string text, bool ensureAscii)
    {
        builder.Append('"');
        foreach (var c in text)
        {
            builder.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                '\b' => "\\b",
                '\f' => "\\f",
                >= ' ' and <= '~' => c.ToString(),
                >= '\x7f' when !ensureAscii => c.ToString(),
                _ => "\\u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture),
            });
        }
        builder.Append('"');
    }
}

/// <summary>
/// The <c>gh</c> calls of <c>publish_github.py</c>, argv for argv, with its error message <c>gh &lt;first three
/// arguments&gt; failed: &lt;stderr or stdout&gt;</c>. A call that creates something (an issue, a sub-issue link) is made once:
/// retried after a 5xx or a timeout it could create the issue twice, which <c>published.json</c> exists to prevent. The other
/// calls get the retry of §7.1.
/// </summary>
internal sealed class SpecPublisher(CliRetry retry)
{
    public async Task<string> GhAsync(bool once, CancellationToken cancellationToken, params string[] args)
    {
        var request = new ProcessRequest("gh", args);
        CliOutcome outcome;
        try
        {
            outcome = once
                ? await retry.RunOnceAsync(request, cancellationToken).ConfigureAwait(false)
                : await retry.RunAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (ProcessStartException e)
        {
            throw new PublishException(e.Message);
        }
        if (outcome.Failure is not null)
        {
            var detail = PyText.Strip(outcome.Result.Stderr) is { Length: > 0 } stderr ? stderr : PyText.Strip(outcome.Result.Stdout);
            throw new PublishException($"gh {string.Join(' ', args.Take(3))} failed: {detail}");
        }
        return PyText.Strip(outcome.Result.Stdout);
    }

    /// <summary><c>with_body_file</c>: the body always goes through <c>--body-file</c>, a temporary file removed afterwards.</summary>
    public async Task<string> WithBodyFileAsync(string body, bool once, CancellationToken cancellationToken, params string[] args)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tmp{Guid.NewGuid():N}.md");
        try
        {
            PyFile.Write(path, body);
            return await GhAsync(once, cancellationToken, [.. args, "--body-file", path]).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

/// <summary>
/// <c>jidota spec publish</c>, ported from <c>publish_github.py</c> (ticket 38): the spec becomes one issue, each ticket an
/// issue attached to it as a sub-issue, every issue added to the Project; the local files are updated as it goes. Exit codes
/// of the script: 0 published, 1 GitHub or CLI error, 2 invalid spec folder (Invariant 12).
/// </summary>
/// <remarks>
/// The destination is the Project and the issues repository of <c>config.json</c>, and nothing else: no <c>--repo</c> /
/// <c>--project</c>, no <c>~/.claude/spec-factory.json</c>, no fallback to the current repository (feature "JidoTa operated
/// from one command"; the reading of Invariant 12 recorded in ARCHITECTURE.md §6 Compatibility). <c>published.json</c> is
/// kept for resumption only: a folder it says was published to another repository is refused.
/// </remarks>
internal static partial class SpecPublish
{
    public const int Published = 0;
    public const int Error = 1;
    public const int InvalidFolder = 2;

    /// <summary>A bad argument list, which argparse exits 2 on: the same code as an invalid folder.</summary>
    public const int BadArgument = 2;

    // PROJECT of the script: what `gh project item-add <number> --owner <owner>` takes.
    [GeneratedRegex(@"^([^/\s]+)/(\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectShape();

    /// <param name="folder">The spec folder, <c>specs/&lt;slug&gt;</c>; optional with <paramref name="target"/>.</param>
    /// <param name="workingDirectory">What a relative <paramref name="folder"/> is under: the current directory, but in tests.</param>
    public static async Task<int> RunAsync(string? folder, bool target, bool dryRun, JidotaPaths paths, SpecPublisher gh,
        TextWriter output, TextWriter error, string? workingDirectory = null, CancellationToken cancellationToken = default)
    {
        if (folder is null && !target)
        {
            await error.WriteLineAsync("error: folder is required unless --target is given").ConfigureAwait(false);
            return BadArgument;
        }

        try
        {
            // Before anything else is read: without `jidota init` there is no destination (feature success criterion).
            var config = JidotaConfig.Load(paths);
            if (target)
            {
                var state = folder is null ? new PublishState("", []) : PublishState.Load(Resolve(workingDirectory, PyPath.Join(folder, "published.json").Native));
                var (repo, project) = Destination(state, config);
                await output.WriteLineAsync($"repo: {repo}").ConfigureAwait(false);
                await output.WriteLineAsync($"project: {project}").ConfigureAwait(false);
                return Published;
            }
            await PublishAsync(folder!, config, dryRun, gh, output, workingDirectory, cancellationToken).ConfigureAwait(false);
            return Published;
        }
        catch (InvalidSpecFolderException e)
        {
            await error.WriteLineAsync($"error: {e.Message}").ConfigureAwait(false);
            return InvalidFolder;
        }
        catch (Exception e) when (e is PublishException or ConfigurationException or JsonException or IOException
                                      or UnauthorizedAccessException or DecoderFallbackException)
        {
            await error.WriteLineAsync($"error: {e.Message}").ConfigureAwait(false);
            return Error;
        }
    }

    /// <summary>
    /// <c>resolve_target</c>, with the configuration in place of every source the script tried: the repository and Project of
    /// <c>config.json</c>, after checking that this folder was not published to another repository.
    /// </summary>
    private static (string Repo, string Project) Destination(PublishState state, JidotaConfig config)
    {
        var repo = config.IssuesRepository;
        if (PyJsonText.Truthy(state.Root["repo"]) && PyJsonText.Str(state.Root["repo"]) != repo)
            throw new PublishException($"this folder was published to {PyJsonText.Str(state.Root["repo"])}, not {repo}");
        if (!ProjectShape().IsMatch(config.Project))
            throw new PublishException($"project '{config.Project}' is not <owner>/<number>, e.g. benkemt/2");
        return (repo, config.Project);
    }

    private static string Resolve(string? workingDirectory, string path) => Path.Combine(workingDirectory ?? Environment.CurrentDirectory, path);

    /// <summary><c>load</c>: <c>spec.md</c>, and the tickets of <c>tickets/*.md</c> by id, sorted by name length then name.</summary>
    private static (string SpecPath, List<(string Id, string Path)> Tickets) Load(string folder, string? workingDirectory)
    {
        var specPath = PyPath.Join(folder, "spec.md").Native;
        if (!File.Exists(Resolve(workingDirectory, specPath)))
            throw new InvalidSpecFolderException($"{specPath} not found");
        var ticketsFolder = PyPath.Join(folder, "tickets").Native;
        var directory = Resolve(workingDirectory, ticketsFolder);
        IEnumerable<string> names = Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*.md").Select(file => Path.GetFileName(file))
                // sorted((folder / "tickets").glob("*.md"), key=lambda p: (len(p.stem), p.stem)): T2 before T10.
                .OrderBy(name => Path.GetFileNameWithoutExtension(name).EnumerateRunes().Count())
                .ThenBy(Path.GetFileNameWithoutExtension, StringComparer.Ordinal)
            : [];
        var tickets = new List<(string Id, string Path)>();
        foreach (var name in names)
        {
            var path = PyPath.Join(ticketsFolder, name).Native;
            var text = PyFile.Read(Resolve(workingDirectory, path));
            var id = SpecMarkdown.Field(text, "id");
            if (string.IsNullOrEmpty(id))
                throw new InvalidSpecFolderException($"{path}: no 'id' in the yaml block");
            if (tickets.Any(t => t.Id == id))
                throw new InvalidSpecFolderException($"{path}: duplicate id {id}");
            SpecMarkdown.Title(text, path);
            tickets.Add((id, path));
        }
        if (tickets.Count == 0)
            throw new InvalidSpecFolderException($"{ticketsFolder}: no ticket");
        return (specPath, tickets);
    }

    /// <summary><c>number_of</c>: the issue number at the end of its URL.</summary>
    private static long NumberOf(string url)
    {
        var last = url.TrimEnd('/').Split('/')[^1];
        return last.Length > 0 && last.All(char.IsDigit)
            ? (long)PyText.Integer(last)
            : throw new PublishException($"invalid literal for int() with base 10: '{last}'");
    }

    /// <summary><c>add_to_project</c>: once per issue; an issue a Project workflow already added is not an error.</summary>
    private static async Task AddToProjectAsync(string project, JsonObject entry, PublishState state, SpecPublisher gh, CancellationToken cancellationToken)
    {
        if (PyJsonText.Truthy(entry["in_project"]))
            return;
        var shape = ProjectShape().Match(project);
        try
        {
            await gh.GhAsync(false, cancellationToken, "project", "item-add", shape.Groups[2].Value, "--owner", shape.Groups[1].Value,
                "--url", PyJsonText.Str(entry["url"])).ConfigureAwait(false);
        }
        catch (PublishException e) when (!e.Message.Contains("Content already exists in this project", StringComparison.Ordinal))
        {
            // A project workflow (auto-add, auto-add sub-issues) may have added the issue already: that message is not caught.
            var hint = e.Message.Contains("scope", StringComparison.Ordinal) ? " Run: gh auth refresh -s project" : "";
            throw new PublishException($"{e.Message}{hint}");
        }
        catch (PublishException)
        {
            // Already in the Project.
        }
        entry["in_project"] = true;
        state.Save();
    }

    /// <summary><c>publish</c> of the script, step for step, with the destination of the configuration.</summary>
    private static async Task PublishAsync(string folder, JidotaConfig config, bool dryRun, SpecPublisher gh, TextWriter output,
        string? workingDirectory, CancellationToken cancellationToken)
    {
        var (specPath, tickets) = Load(folder, workingDirectory);
        var spec = PyFile.Read(Resolve(workingDirectory, specPath));
        var specTitle = SpecMarkdown.SpecIssueTitle(spec, specPath);
        var state = PublishState.Load(Resolve(workingDirectory, PyPath.Join(folder, "published.json").Native));
        var (repo, project) = Destination(state, config);
        var root = state.Root;
        root["repo"] = repo;
        root["project"] = project;
        if (!root.ContainsKey("tickets"))
            root["tickets"] = new JsonObject();
        var published = root["tickets"] as JsonObject ?? throw new PublishException("published.json: 'tickets' is not an object");

        if (dryRun)
        {
            await output.WriteLineAsync($"repo: {repo}").ConfigureAwait(false);
            await output.WriteLineAsync($"project: {project}").ConfigureAwait(false);
            var specState = root.ContainsKey("spec") ? "exists " + PyJsonText.String(root["spec"]?["url"], "the spec url") : "create";
            await output.WriteLineAsync($"spec: {specState} — {specTitle}").ConfigureAwait(false);
            foreach (var (id, path) in tickets)
            {
                var done = published[id];
                var title = SpecMarkdown.TicketTitle(PyFile.Read(Resolve(workingDirectory, path)), path);
                var ticketState = PyJsonText.Truthy(done) ? "exists " + PyJsonText.String(done!["url"], $"the url of {id}") : "create";
                await output.WriteLineAsync($"{id}: {ticketState} — {title}").ConfigureAwait(false);
            }
            return;
        }

        if (!root.ContainsKey("spec"))
        {
            var url = await gh.WithBodyFileAsync(SpecMarkdown.Body(spec), true, cancellationToken, "issue", "create", "-R", repo, "--title", specTitle)
                .ConfigureAwait(false);
            root["spec"] = new JsonObject { ["url"] = url, ["number"] = NumberOf(url) };
            state.Save();
            await output.WriteLineAsync($"spec: {url}").ConfigureAwait(false);
        }
        var specEntry = root["spec"] as JsonObject ?? throw new PublishException("published.json: 'spec' is not an object");
        var specUrl = PyJsonText.Str(specEntry["url"]);
        var specNumber = PyJsonText.Str(specEntry["number"]);
        await AddToProjectAsync(project, specEntry, state, gh, cancellationToken).ConfigureAwait(false);

        foreach (var (id, path) in tickets)
        {
            var file = Resolve(workingDirectory, path);
            var text = SpecMarkdown.SetField(PyFile.Read(file), "parent_spec", specUrl);
            PyFile.Write(file, text);
            if (published[id] is { } recorded && PyJsonText.Truthy(recorded) && recorded is not JsonObject)
                throw new PublishException($"published.json: the entry of {id} is not an object");
            var done = published[id] as JsonObject;
            if (!PyJsonText.Truthy(done))
            {
                var url = await gh.WithBodyFileAsync(SpecMarkdown.Body(text), true, cancellationToken, "issue", "create", "-R", repo, "--title",
                    SpecMarkdown.TicketTitle(text, path)).ConfigureAwait(false);
                published[id] = done = new JsonObject { ["url"] = url, ["number"] = NumberOf(url), ["linked"] = false };
                state.Save();
                await output.WriteLineAsync($"{id}: {url}").ConfigureAwait(false);
            }
            var number = PyJsonText.Str(done!["number"]);
            if (!PyJsonText.Truthy(done["linked"]))
            {
                // The sub-issue API takes the issue's id, not its number.
                var issueId = await gh.GhAsync(false, cancellationToken, "api", $"repos/{repo}/issues/{number}", "--jq", ".id").ConfigureAwait(false);
                await gh.GhAsync(true, cancellationToken, "api", "-X", "POST", $"repos/{repo}/issues/{specNumber}/sub_issues", "-F", $"sub_issue_id={issueId}")
                    .ConfigureAwait(false);
                done["linked"] = true;
                state.Save();
            }
            await AddToProjectAsync(project, done, state, gh, cancellationToken).ConfigureAwait(false);
            PyFile.Write(file, SpecMarkdown.SetField(text, "key", $"\"#{number}\""));
        }

        var children = string.Join(", ", tickets.Select(t => PyJsonText.String(published[t.Id]?["url"], $"the url of {t.Id}")));
        spec = SpecMarkdown.SetField(spec, "child_specs", $"[{children}]");
        PyFile.Write(Resolve(workingDirectory, specPath), spec);
        await gh.WithBodyFileAsync(SpecMarkdown.Body(spec), false, cancellationToken, "issue", "edit", specNumber, "-R", repo).ConfigureAwait(false);
        await output.WriteLineAsync($"done: {specUrl} with {tickets.Count} sub-issues, all in project {project}").ConfigureAwait(false);
    }
}
