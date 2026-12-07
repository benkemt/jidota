using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jidota;

/// <summary>
/// <c>&lt;data&gt;/jidota/config.json</c>: the one configuration, written by <c>jidota init</c> (ticket 13)
/// and read by every command (ARCHITECTURE.md §2.2 Configuration, §5, §8.3). It never holds a secret
/// (Invariant 11): the PostgreSQL password is in <c>secrets.json</c> (<see cref="Data.LocalSecrets"/>).
/// Properties are written in camelCase; durations carry their unit in their name.
/// </summary>
internal sealed record JidotaConfig
{
    /// <summary>GitHub Project holding the specs and tickets, <c>owner/number</c>; asked by <c>jidota init</c>.</summary>
    public required string Project { get; init; }

    /// <summary>GitHub repository the spec factory creates issues in, <c>owner/repo</c>; asked by <c>jidota init</c>.</summary>
    public required string IssuesRepository { get; init; }

    public int PollIntervalMinutes { get; init; } = 5;

    public int ParallelJobs { get; init; } = 3;

    public IReadOnlyList<string> Reviewers { get; init; } = ["security", "code"];

    public int MaxReworkRounds { get; init; } = 2;

    public int RunDurationMinutes { get; init; } = 60;

    /// <summary>Passed to <c>--max-budget-usd</c>.</summary>
    public decimal RunBudgetUsd { get; init; } = 10m;

    /// <summary>Default <c>&lt;data&gt;/jidota/clones</c>, applied by <see cref="Load"/> when absent.</summary>
    public string? ClonesFolder { get; init; }

    /// <summary>Set by <c>jidota init</c>; the password is not here.</summary>
    public required PostgresConnection Postgres { get; init; }

    /// <summary>
    /// Port of the local API and dashboard, on <c>127.0.0.1</c>. Not decided (§8.3): 7341 is an
    /// arbitrary default, away from the ports development servers usually take (3000, 5000–5001,
    /// 8080), so the dashboard rarely clashes with the owner's own work.
    /// </summary>
    public int ApiPort { get; init; } = 7341;

    /// <summary>
    /// <c>utilization</c> of an <c>allowed_warning</c> rate-limit event above which no new run
    /// starts (ticket 28). Not decided (§8.3): no default; absent means no threshold.
    /// </summary>
    public double? QuotaWarningThreshold { get; init; }

    /// <summary>
    /// Per code repository, keyed <c>&lt;host&gt;/&lt;repo&gt;</c> as <c>github.com/owner/name</c> (any case):
    /// the build and test commands its agents may run (§9.1, ticket 17). Written by the owner, never
    /// read from the code repository, which is untrusted (§3) and must not grant itself permissions.
    /// A repository with no entry gets no build or test command. Absent (not written) until the owner adds one.
    /// </summary>
    public IReadOnlyDictionary<string, RepositoryConfig>? Repos { get; init; }

    // Computed from the stored minutes: not written to config.json.
    [JsonIgnore]
    public TimeSpan PollInterval => TimeSpan.FromMinutes(PollIntervalMinutes);

    [JsonIgnore]
    public TimeSpan RunDuration => TimeSpan.FromMinutes(RunDurationMinutes);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Reads <c>config.json</c>, with the defaults of the fields it does not hold. A missing or
    /// invalid file is a <see cref="ConfigurationException"/> that says to run <c>jidota init</c>.
    /// </summary>
    public static JidotaConfig Load(JidotaPaths paths)
    {
        var file = paths.ConfigFile;
        if (!File.Exists(file))
            throw new ConfigurationException($"No configuration at {file}: run `jidota init` first.");

        JidotaConfig? config;
        try
        {
            using var stream = File.OpenRead(file);
            config = JsonSerializer.Deserialize<JidotaConfig>(stream, JsonOptions);
        }
        catch (JsonException e)
        {
            // The JSON message names the path and field; config.json holds no secret (Invariant 11).
            throw new ConfigurationException($"The configuration {file} is invalid ({e.Message}): run `jidota init` again.", e);
        }

        if (config is null)
            throw new ConfigurationException($"The configuration {file} is empty: run `jidota init` again.");

        return config with { ClonesFolder = config.ClonesFolder ?? paths.DefaultClonesFolder };
    }

    /// <summary>Writes <c>config.json</c> (by <c>jidota init</c>), creating the jidota folder.</summary>
    public void Save(JidotaPaths paths)
    {
        Directory.CreateDirectory(paths.Root);
        File.WriteAllText(paths.ConfigFile, JsonSerializer.Serialize(this, JsonOptions));
    }
}

/// <summary>The settings of one code repository in <c>config.json</c> (<see cref="JidotaConfig.Repos"/>).</summary>
internal sealed record RepositoryConfig
{
    /// <summary>
    /// Bash commands in the permission rule syntax of Claude Code, without <c>Bash(…)</c>:
    /// <c>"dotnet build:*"</c> becomes the allow rule <c>Bash(dotnet build:*)</c>.
    /// </summary>
    public IReadOnlyList<string> AllowedCommands { get; init; } = [];
}

/// <summary>Where the JidoTa database is; the password is in <c>secrets.json</c>.</summary>
internal sealed record PostgresConnection
{
    public required string Host { get; init; }

    public required int Port { get; init; }

    public required string Database { get; init; }

    public required string User { get; init; }
}

/// <summary>A missing or unreadable <c>config.json</c>; the message says what to run.</summary>
internal sealed class ConfigurationException(string message, Exception? inner = null)
    : Exception(message, inner);
