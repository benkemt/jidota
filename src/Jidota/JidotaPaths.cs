namespace Jidota;

/// <summary>
/// The jidota folder and the files in it (ARCHITECTURE.md §2.2 Paths, §5). <c>&lt;data&gt;</c> is
/// <see cref="Environment.SpecialFolder.LocalApplicationData"/>: <c>%LOCALAPPDATA%</c> on Windows,
/// <c>$XDG_DATA_HOME</c> or <c>~/.local/share</c> on Linux — the same code on both. Every path is
/// built with <see cref="Path.Combine(string, string)"/>, never a hard-coded separator.
/// </summary>
internal sealed class JidotaPaths(string dataFolder)
{
    /// <summary>The paths of the current user's <c>&lt;data&gt;</c> folder.</summary>
    public static JidotaPaths Default =>
        new(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify));

    /// <summary><c>&lt;data&gt;</c>, injected so tests can use a temporary folder.</summary>
    public string DataFolder { get; } = dataFolder;

    /// <summary><c>&lt;data&gt;/jidota/</c>.</summary>
    public string Root => Path.Combine(DataFolder, "jidota");

    public string ConfigFile => Path.Combine(Root, "config.json");

    public string SecretsFile => Path.Combine(Root, "secrets.json");

    public string ApiTokenFile => Path.Combine(Root, "api.token");

    /// <summary>The folder of the daily log files (ticket 03).</summary>
    public string LogsFolder => Path.Combine(Root, "logs");

    /// <summary>Default of the clones folder of <c>config.json</c>.</summary>
    public string DefaultClonesFolder => Path.Combine(Root, "clones");

    /// <summary><c>&lt;data&gt;/jidota/worktrees/</c>: one worktree per job, <c>worktrees/&lt;job-id&gt;</c> (ticket 08).</summary>
    public string WorktreesFolder => Path.Combine(Root, "worktrees");

    /// <summary>
    /// <c>&lt;data&gt;/jidota/jobs/</c>: one job folder per job, <c>jobs/&lt;job-id&gt;</c> (§5), where agents
    /// read and write the job files and <c>system-&lt;agent&gt;.md</c> of every run is kept (ticket 18).
    /// </summary>
    public string JobsFolder => Path.Combine(Root, "jobs");

    /// <summary>
    /// <c>&lt;data&gt;/jidota/settings/</c>: the <c>--settings</c> file of each code repository,
    /// <c>settings/&lt;host&gt;/&lt;repo&gt;.json</c> (ticket 17).
    /// </summary>
    public string SettingsFolder => Path.Combine(Root, "settings");
}
