using System.Text.Json;
using System.Text.Json.Nodes;
using Jidota.Hosts;

namespace Jidota.Agents.Settings;

/// <summary>
/// Writes the <c>--settings</c> file every agent run of a code repository gets (ARCHITECTURE.md §4
/// <c>Agents/Settings</c>, §9.1, ticket 17): the permissions that let agents work unattended, and
/// nothing more. A run in print mode cannot answer a prompt: with <c>--permission-prompts none</c>,
/// what these rules do not allow is denied, and the job goes to needs-human (§7.1).
/// </summary>
internal sealed class RepositorySettings(JidotaPaths paths)
{
    /// <summary>
    /// Writes are not listed as <c>Edit</c> rules: one file serves every job of the repository, and a
    /// rule cannot name the job folder of one run (Claude Code has no placeholder for the <c>--add-dir</c>
    /// folders). <c>acceptEdits</c> accepts edits in the working directory and the added folders only,
    /// which are the worktree and the job folder of each run (§4 One agent run); any other edit asks, so is
    /// denied. Never a bypass mode while runs are not isolated (Invariant 13).
    /// </summary>
    public const string DefaultMode = "acceptEdits";

    /// <summary>The built-in tools an agent reads with (<c>Edit</c> rules cover Write too).</summary>
    public static readonly IReadOnlyList<string> ReadTools = ["Read", "Grep", "Glob"];

    /// <summary>The git commands the agent files use, in the permission rule syntax.</summary>
    public static readonly IReadOnlyList<string> GitRules =
    [
        "Bash(git status:*)",
        "Bash(git diff:*)",
        "Bash(git log:*)",
        "Bash(git show:*)",
        "Bash(git branch --show-current)",
        "Bash(git rev-parse:*)",
        "Bash(git grep:*)",
        "Bash(git add:*)",
        "Bash(git commit:*)",
        "Bash(git checkout --:*)",
        "Bash(git merge:*)",
    ];

    /// <summary>
    /// Always denied, whatever the repository: web tools (data leaves the machine, untrusted pages come
    /// in), <c>git push</c> (only <c>Hosts/Git</c> pushes, Invariant 2) and <c>git stash</c> (the stash is
    /// shared by every worktree of a clone, §11). A deny wins over any allow, the owner's included.
    /// </summary>
    public static readonly IReadOnlyList<string> DenyRules = ["WebFetch", "WebSearch", "Bash(git push:*)", "Bash(git stash:*)"];

    /// <summary><c>&lt;data&gt;/jidota/settings/&lt;host&gt;/&lt;repo&gt;.json</c>, from the repository key.</summary>
    public string PathOf(RemoteRepository repository) =>
        Path.Combine([paths.SettingsFolder, .. repository.Key.Split('/')]) + ".json";

    /// <summary>
    /// Writes the settings of <paramref name="repository"/> when the file is missing or no longer
    /// matches <paramref name="config"/>, and returns its path. Called before each run, so the first
    /// run of a repository creates it and a change of its configuration rewrites it.
    /// </summary>
    public string Write(RemoteRepository repository, JidotaConfig config)
    {
        var path = PathOf(repository);
        var content = Build(CommandsOf(repository, config)).ToJsonString(Json);
        if (File.Exists(path) && File.ReadAllText(path) == content)
            return path;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Written aside then moved: a run starting in parallel never reads half a file.
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temporary, content);
        File.Move(temporary, path, overwrite: true);
        return path;
    }

    /// <summary>The allowed commands of the repository in <c>config.json</c>; none without an entry.</summary>
    public static IReadOnlyList<string> CommandsOf(RemoteRepository repository, JidotaConfig config)
    {
        // Keys are compared as RemoteRepository.Key is built: lower-cased.
        var entry = (config.Repos ?? new Dictionary<string, RepositoryConfig>()).FirstOrDefault(r => string.Equals(r.Key.Trim().TrimEnd('/'), repository.Key, StringComparison.OrdinalIgnoreCase));
        return entry.Value?.AllowedCommands ?? [];
    }

    /// <summary>The settings document: permissions only, no <c>sandbox</c> key (the sandbox is not decided, §9.1).</summary>
    public static JsonObject Build(IReadOnlyList<string> allowedCommands)
    {
        var allow = new List<string>(ReadTools);
        allow.AddRange(GitRules);
        foreach (var command in allowedCommands)
        {
            var rule = command.Trim();
            if (rule.Length == 0)
                throw new ConfigurationException("An allowed command of `repos` in config.json is empty.");
            if (rule.Contains('(') || rule.Contains(')'))
                throw new ConfigurationException($"The allowed command '{rule}' of `repos` in config.json is written without Bash(…), as \"dotnet build:*\".");
            allow.Add($"Bash({rule})");
        }

        return new JsonObject
        {
            ["permissions"] = new JsonObject
            {
                ["defaultMode"] = DefaultMode,
                ["allow"] = new JsonArray([.. allow.Distinct(StringComparer.Ordinal).Select(r => (JsonNode)r!)]),
                ["deny"] = new JsonArray([.. DenyRules.Select(r => (JsonNode)r!)]),
            },
        };
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
}
