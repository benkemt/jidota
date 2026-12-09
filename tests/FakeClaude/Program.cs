using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

// FakeClaude (ticket 16): started in place of `claude -p …`, driven by the scenario file named in
// FAKE_CLAUDE_SCENARIO. No network, no Claude account: it only reads the scenario and the fixture,
// writes files and runs git.
//
// Each call, in this order:
//   0. with FAKE_CLAUDE_DATABASE (a PostgreSQL connection string, ticket 44), reads the end status of
//      the agent_runs row of its session (--session-id or --resume) as the process starts, for
//      Invariant 3; recorded with the call, null when there is no row;
//   1. appends its argv, working directory and process id to <scenario>.argv.json (a JSON array,
//      one entry per call), which also numbers the call;
//   2. takes the scenario of that call: the scenario file is one scenario (every call), a list
//      consumed in order, one per call (build, then reviewers, then approver), or an object
//      {"agents": {"<agent>": scenario}} chosen by the agent of the call (the <agent> of
//      --append-system-prompt-file system-<agent>.md), for jobs running side by side (ticket 44);
//   3. prints the lines of `stdout` byte for byte, with `lineDelayMs` between lines;
//   4. writes each file of `writeFiles`;
//   5. with `commit`, adds a change and a commit in the worktree, as a builder does;
//   6. with `hang`, sleeps until killed; otherwise exits with `exitCode`.
// A scenario it cannot follow exits 2 with the reason on stderr.

const int ScenarioError = 2;

try
{
    var scenarioPath = Environment.GetEnvironmentVariable("FAKE_CLAUDE_SCENARIO") is { Length: > 0 } named
        ? Path.GetFullPath(named)
        : throw new ScenarioException("FAKE_CLAUDE_SCENARIO is not set");
    var runRow = await RunRow.ReadAsync(args);
    var call = CallLog.Append(scenarioPath, args, runRow);
    var scenario = Scenario.Load(scenarioPath, call, Agent.Of(args));
    var prompt = Prompt.Of(args);

    if (scenario.Stdout is { } stdout)
        await Replay(Resolve(stdout), scenario.LineDelayMs);

    foreach (var file in scenario.WriteFiles)
    {
        var path = Path.GetFullPath(prompt.Fill(file.Path));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, prompt.Fill(file.Content));
    }

    if (scenario.Commit)
        Commit(prompt.Worktree ?? Environment.CurrentDirectory, call, prompt.JobId);

    if (scenario.Hang)
        Thread.Sleep(Timeout.Infinite);
    return scenario.ExitCode;
}
catch (Exception e) when (e is ScenarioException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"fake-claude: {e.Message}");
    return ScenarioError;
}

// A relative stdout path is taken from FakeClaude's own folder, the test output, where Fixtures/ is copied:
// "Fixtures/stream-json/finished.jsonl" works from any working directory.
static string Resolve(string path) => Path.GetFullPath(path, AppContext.BaseDirectory);

// The bytes of the file, cut after each "\n" and written as they are: no re-encoding, no line ending
// changed, a missing last newline kept.
static async Task Replay(string path, int lineDelayMs)
{
    if (!File.Exists(path))
        throw new ScenarioException($"stdout file not found: {path}");
    var bytes = await File.ReadAllBytesAsync(path);
    await using var output = Console.OpenStandardOutput();
    var start = 0;
    while (start < bytes.Length)
    {
        var end = Array.IndexOf(bytes, (byte)'\n', start);
        end = end < 0 ? bytes.Length : end + 1;
        if (start > 0 && lineDelayMs > 0)
            await Task.Delay(lineDelayMs);
        await output.WriteAsync(bytes.AsMemory(start, end - start));
        await output.FlushAsync();
        start = end;
    }
}

// One change and one commit in the worktree. The identity is the user's when git has one, else a
// fixed one, so the commit works on a build agent with no git identity.
static void Commit(string worktree, int call, string? jobId)
{
    File.AppendAllText(Path.Combine(worktree, "fake-claude.txt"), $"change of call {call}\n");
    Git(worktree, "add", "-A");
    string[] identity = TryGit(worktree, "config", "user.email").Length == 0
        ? ["-c", "user.name=FakeClaude", "-c", "user.email=fake-claude@example.invalid"]
        : [];
    Git(worktree, [.. identity, "commit", "--quiet", "-m", $"FakeClaude change {call}" + (jobId is null ? "" : $" ({jobId})")]);
}

static string Git(string workingDirectory, params string[] arguments) => RunGit(workingDirectory, check: true, arguments);

static string TryGit(string workingDirectory, params string[] arguments) => RunGit(workingDirectory, check: false, arguments);

static string RunGit(string workingDirectory, bool check, string[] arguments)
{
    var info = new ProcessStartInfo("git")
    {
        UseShellExecute = false,
        WorkingDirectory = workingDirectory,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };
    foreach (var argument in arguments)
        info.ArgumentList.Add(argument);
    using var process = Process.Start(info)!;
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEnd();
    process.WaitForExit();
    if (check && process.ExitCode != 0)
        throw new ScenarioException($"git {string.Join(' ', arguments)} failed in {workingDirectory}: {stderr.Trim()}");
    return stdout.Result.Trim();
}

/// <summary>A scenario that cannot be followed: exit 2, the reason on stderr.</summary>
internal sealed class ScenarioException(string message) : Exception(message);

/// <summary>
/// One call as recorded in <c>&lt;scenario&gt;.argv.json</c>, for the tests of ticket 18; <paramref name="RunRow"/> is the end
/// status of the call's <c>agent_runs</c> row as the process started (ticket 44), absent without FAKE_CLAUDE_DATABASE.
/// </summary>
internal sealed record CallRecord(string[] Args, string WorkingDirectory, int ProcessId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RunRow = null);

/// <summary>The agent of a call: <c>&lt;agent&gt;</c> of <c>--append-system-prompt-file …/system-&lt;agent&gt;.md</c> (ticket 18).</summary>
internal static class Agent
{
    public static string? Of(string[] args)
    {
        var at = Array.IndexOf(args, "--append-system-prompt-file");
        if (at < 0 || at + 1 >= args.Length)
            return null;
        var name = Path.GetFileNameWithoutExtension(args[at + 1]);
        return name.StartsWith("system-", StringComparison.Ordinal) ? name["system-".Length..] : null;
    }
}

/// <summary>
/// Invariant 3 seen from the agent's side (ticket 44): the <c>agent_runs</c> row of the session this process was started
/// with, read before anything else. "running" proves the row was written before the process started.
/// </summary>
internal static class RunRow
{
    public const string Missing = "missing";

    public static async Task<string?> ReadAsync(string[] args)
    {
        if (Environment.GetEnvironmentVariable("FAKE_CLAUDE_DATABASE") is not { Length: > 0 } connectionString)
            return null;
        var at = Array.FindIndex(args, a => a is "--session-id" or "--resume");
        if (at < 0 || at + 1 >= args.Length || !Guid.TryParse(args[at + 1], out var session))
            return Missing;
        await using var connection = new Npgsql.NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        // The last row of the session: a rework resumes the builder's session, whose earlier runs are closed.
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT end_status FROM agent_runs WHERE session_id = @session ORDER BY id DESC LIMIT 1", connection);
        command.Parameters.AddWithValue("session", session);
        return await command.ExecuteScalarAsync() as string ?? Missing;
    }
}

internal static class CallLog
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>
    /// Appends this call to <c>&lt;scenario&gt;.argv.json</c> and returns its number, from 0. The file is held
    /// exclusively while it is read and rewritten: reviewers run in parallel (§7.4), and two calls must
    /// neither take the same scenario of a list nor lose each other's entry.
    /// </summary>
    public static int Append(string scenarioPath, string[] args, string? runRow = null)
    {
        var path = scenarioPath + ".argv.json";
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try
            {
                using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                var calls = file.Length == 0 ? [] : JsonSerializer.Deserialize<List<CallRecord>>(file, Json) ?? [];
                calls.Add(new CallRecord(args, Environment.CurrentDirectory, Environment.ProcessId, runRow));
                file.SetLength(0);
                JsonSerializer.Serialize(file, calls, Json);
                return calls.Count - 1;
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                // Held by another call: try again.
                Thread.Sleep(20);
            }
        }
    }
}

internal sealed record WriteFile(string Path, string Content);

internal sealed record Scenario
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        // A misspelt key fails the call instead of being ignored.
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public string? Stdout { get; init; }
    public int LineDelayMs { get; init; }
    public List<WriteFile> WriteFiles { get; init; } = [];
    public bool Commit { get; init; }
    public int ExitCode { get; init; }
    public bool Hang { get; init; }

    /// <summary>
    /// The scenario of call <paramref name="call"/>: the only one, the next of the list, or the one of
    /// <paramref name="agent"/> in an <c>agents</c> object.
    /// </summary>
    public static Scenario Load(string path, int call, string? agent = null)
    {
        if (!File.Exists(path))
            throw new ScenarioException($"scenario not found: {path}");
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("agents", out var agents))
                return agent is not null && agents.TryGetProperty(agent, out var mine)
                    ? mine.Deserialize<Scenario>(Json)!
                    : throw new ScenarioException($"no scenario for agent {agent ?? "(none)"}");
            if (root.ValueKind != JsonValueKind.Array)
                return root.Deserialize<Scenario>(Json)!;
            if (call >= root.GetArrayLength())
                throw new ScenarioException($"call {call + 1} but the scenario list has {root.GetArrayLength()}");
            return root[call].Deserialize<Scenario>(Json)!;
        }
        catch (JsonException e)
        {
            throw new ScenarioException($"invalid scenario {path}: {e.Message}");
        }
    }
}

/// <summary>
/// The paths of the task (the argument after <c>-p</c>), in the forms of ticket 18:
/// <c>Mode: rework. Job folder: &lt;job folder&gt;. Round folder: &lt;job folder&gt;/round-&lt;n&gt;/. Worktree: &lt;worktree&gt;</c>.
/// </summary>
internal sealed partial record Prompt(string? JobFolder, string? RoundFolder, string? Worktree)
{
    /// <summary>The job id: the name of the job folder (<c>&lt;data&gt;/jidota/jobs/&lt;job-id&gt;</c>).</summary>
    public string? JobId => JobFolder is null ? null : Path.GetFileName(JobFolder);

    // A value runs to the next ". <label>:" or to the end, its final "." left out: a path holding
    // ". " or ":" still reads whole.
    [GeneratedRegex(@"(?<label>Job folder|Round folder|Worktree): (?<value>.*?)(?=\. (?:Mode|Job folder|Round folder|Worktree): |\.?$)", RegexOptions.Singleline)]
    private static partial Regex Field();

    public static Prompt Of(string[] args)
    {
        var at = Array.FindIndex(args, a => a is "-p" or "--print");
        var task = at >= 0 && at + 1 < args.Length ? args[at + 1] : "";
        var fields = Field().Matches(task).ToDictionary(m => m.Groups["label"].Value, m => Trim(m.Groups["value"].Value));
        return new Prompt(fields.GetValueOrDefault("Job folder"), fields.GetValueOrDefault("Round folder"), fields.GetValueOrDefault("Worktree"));
    }

    // "<job folder>/round-1/" ends with a separator: "{roundFolder}/review-x.md" must not get two.
    private static string Trim(string path) => path.Length > 1 ? path.TrimEnd('/', '\\') : path;

    /// <summary>Replaces <c>{jobFolder}</c>, <c>{roundFolder}</c>, <c>{worktree}</c> and <c>{jobId}</c>; other braces stay.</summary>
    public string Fill(string text) => text
        .Replace("{jobFolder}", Needed(JobFolder, "{jobFolder}", text))
        .Replace("{roundFolder}", Needed(RoundFolder, "{roundFolder}", text))
        .Replace("{worktree}", Needed(Worktree, "{worktree}", text))
        .Replace("{jobId}", Needed(JobId, "{jobId}", text));

    private static string Needed(string? value, string placeholder, string text) =>
        value ?? (text.Contains(placeholder, StringComparison.Ordinal)
            ? throw new ScenarioException($"{placeholder} is used but the task gives no such path")
            : placeholder);
}
