using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Jidota.Hosts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Tests.Agents;

// Ticket 16: tests/FakeClaude, the `claude` of the end-to-end tests, run as a real process.
[Trait("Category", "Integration")]
public sealed class FakeClaudeTests : IDisposable
{
    internal static readonly string Executable =
        Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "FakeClaude.exe" : "FakeClaude");

    private const string JobId = "001-t1-first-job";
    private static readonly string FixtureFolder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "stream-json");

    private readonly string _root = Directory.CreateTempSubdirectory("jidota-fake-claude-").FullName;
    private readonly string _jobFolder;
    private readonly string _worktree;

    public FakeClaudeTests()
    {
        _jobFolder = Directory.CreateDirectory(Path.Combine(_root, "jobs", JobId)).FullName;
        _worktree = Directory.CreateDirectory(Path.Combine(_root, "worktrees", JobId)).FullName;
        Git("init", "--quiet", "--initial-branch=main");
        File.WriteAllText(Path.Combine(_worktree, "README.md"), "demo\n");
        Git("add", "-A");
        Git("-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "--quiet", "-m", "first");
    }

    public void Dispose()
    {
        // git makes its object files read-only.
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private string Scenario(string json, string name = "scenario.json")
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, json);
        return path;
    }

    private string BuildTask => $"Mode: build. Job folder: {_jobFolder}. Worktree: {_worktree}";

    private string ReviewTask(int round) => $"Job folder: {_jobFolder}. Round folder: {_jobFolder}/round-{round}/. Worktree: {_worktree}";

    private static string[] Command(string task) => ["-p", task, "--output-format", "stream-json", "--verbose"];

    // No Claude account and no network: the tokens are removed and every proxy points to a closed port.
    private Task<ProcessResult> RunAsync(string scenario, string[] arguments, TimeSpan? timeout = null) =>
        new ProcessRunner(NullLogger<ProcessRunner>.Instance).RunAsync(new ProcessRequest(Executable, arguments)
        {
            WorkingDirectory = _worktree,
            Timeout = timeout ?? TimeSpan.FromSeconds(60),
            Environment = new Dictionary<string, string?>
            {
                ["FAKE_CLAUDE_SCENARIO"] = scenario,
                ["CLAUDE_CODE_OAUTH_TOKEN"] = null,
                ["ANTHROPIC_API_KEY"] = null,
                ["HTTP_PROXY"] = "http://127.0.0.1:9",
                ["HTTPS_PROXY"] = "http://127.0.0.1:9",
            },
        });

    private static List<Call> Calls(string scenario) =>
        JsonSerializer.Deserialize<List<Call>>(File.ReadAllText(scenario + ".argv.json"), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    private sealed record Call(string[] Args, string WorkingDirectory, int ProcessId);

    private string Git(params string[] arguments)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = _worktree, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)}: {process.StandardError.ReadToEnd()}");
        return output.Trim();
    }

    private const string Finished = """
        {
          "stdout": "Fixtures/stream-json/finished.jsonl",
          "lineDelayMs": 0,
          "writeFiles": [{ "path": "{jobFolder}/build.md", "content": "STATUS: DONE\n\n# Build — {jobId}\n" }],
          "commit": true,
          "exitCode": 0,
          "hang": false
        }
        """;

    [Fact]
    public async Task The_finished_scenario_prints_the_fixture_unchanged_writes_build_md_and_commits()
    {
        var scenario = Scenario(Finished);

        var result = await RunAsync(scenario, Command(BuildTask));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(File.ReadAllText(Path.Combine(FixtureFolder, "finished.jsonl")), result.Stdout);
        Assert.Equal("", result.Stderr);
        Assert.Equal($"STATUS: DONE\n\n# Build — {JobId}\n", File.ReadAllText(Path.Combine(_jobFolder, "build.md")));
        // One change and one commit, as a builder leaves the worktree: clean, one commit ahead.
        Assert.Equal("2", Git("rev-list", "--count", "HEAD"));
        Assert.Equal($"FakeClaude change 0 ({JobId})", Git("log", "-1", "--format=%s"));
        Assert.Equal("", Git("status", "--porcelain"));
    }

    public static TheoryData<string> Fixtures() =>
        [.. Directory.EnumerateFiles(FixtureFolder, "*.jsonl").Select(f => Path.GetFileName(f)).Order()];

    [Theory]
    [MemberData(nameof(Fixtures))]
    public async Task Every_fixture_is_replayed_byte_for_byte(string fixture)
    {
        var scenario = Scenario($$"""{ "stdout": "Fixtures/stream-json/{{fixture}}" }""");

        var (exitCode, stdout) = await RunRawAsync(scenario);

        Assert.Equal(0, exitCode);
        Assert.Equal(File.ReadAllBytes(Path.Combine(FixtureFolder, fixture)), stdout);
    }

    [Fact]
    public async Task Line_endings_non_ascii_text_and_a_missing_last_newline_are_kept()
    {
        var bytes = Encoding.UTF8.GetBytes("{\"a\":\"é — ✓\"}\r\n{\"b\":1}\n{\"c\":2}");
        var file = Path.Combine(_root, "odd.jsonl");
        File.WriteAllBytes(file, bytes);
        var scenario = Scenario(JsonSerializer.Serialize(new { stdout = file }));

        var (exitCode, stdout) = await RunRawAsync(scenario);

        Assert.Equal(0, exitCode);
        Assert.Equal(bytes, stdout);
    }

    // The process runner decodes stdout as text: the bytes are read here from the raw stream.
    private async Task<(int ExitCode, byte[] Stdout)> RunRawAsync(string scenario)
    {
        var info = new ProcessStartInfo(Executable) { WorkingDirectory = _worktree, RedirectStandardOutput = true, UseShellExecute = false };
        info.ArgumentList.Add("-p");
        info.ArgumentList.Add(BuildTask);
        info.Environment["FAKE_CLAUDE_SCENARIO"] = scenario;
        using var process = Process.Start(info)!;
        using var bytes = new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(bytes);
        await process.WaitForExitAsync();
        return (process.ExitCode, bytes.ToArray());
    }

    [Fact]
    public async Task Lines_come_with_the_delay_between_them_and_the_exit_code_is_the_scenario_one()
    {
        var scenario = Scenario("""{ "stdout": "Fixtures/stream-json/finished.jsonl", "lineDelayMs": 100, "exitCode": 3 }""");
        var watch = Stopwatch.StartNew();

        var result = await RunAsync(scenario, Command(BuildTask));

        // 15 lines, 14 delays of 100 ms.
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(1400), $"{watch.Elapsed}");
        Assert.Equal(3, result.ExitCode);
        Assert.Equal(15, result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public async Task A_hanging_run_is_killed_by_a_one_second_timeout_of_the_process_runner()
    {
        var scenario = Scenario("""{ "stdout": "Fixtures/stream-json/finished.jsonl", "hang": true }""");
        var watch = Stopwatch.StartNew();

        var result = await RunAsync(scenario, Command(BuildTask), TimeSpan.FromSeconds(1));

        Assert.True(result.TimedOut);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"{watch.Elapsed}");
        // It printed its output, then waited until killed: the process is gone.
        Assert.Contains("\"type\":\"result\"", result.Stdout);
        var pid = Assert.Single(Calls(scenario)).ProcessId;
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
    }

    [Fact]
    public async Task Every_argument_and_the_working_directory_are_recorded_as_passed()
    {
        var scenario = Scenario("""{ "stdout": "Fixtures/stream-json/finished.jsonl" }""");
        var sessionId = Guid.NewGuid().ToString();
        string[] arguments =
        [
            "-p", BuildTask,
            "--append-system-prompt-file", Path.Combine(_jobFolder, "system-builder.md"),
            "--model", "opus", "--tools", "Read,Edit,Write,Bash",
            "--settings", Path.Combine(_root, "settings", "demo app.json"),
            "--setting-sources", "user", "--strict-mcp-config", "--permission-prompts", "none",
            "--session-id", sessionId, "--add-dir", _jobFolder,
            "--output-format", "stream-json", "--verbose", "--max-budget-usd", "5",
            "a \"quoted\" & | > value", "", "back\\slash\\",
        ];

        await RunAsync(scenario, arguments);

        var call = Assert.Single(Calls(scenario));
        Assert.Equal(arguments, call.Args);
        Assert.Equal(Path.GetFullPath(_worktree).TrimEnd(Path.DirectorySeparatorChar), call.WorkingDirectory.TrimEnd(Path.DirectorySeparatorChar), ignoreCase: OperatingSystem.IsWindows());
    }

    [Fact]
    public async Task A_scenario_list_is_consumed_in_order_one_per_call()
    {
        var scenario = Scenario("""
            [
              { "stdout": "Fixtures/stream-json/finished.jsonl", "writeFiles": [{ "path": "{jobFolder}/build.md", "content": "STATUS: DONE\n" }], "commit": true },
              { "stdout": "Fixtures/stream-json/tool-error.jsonl", "writeFiles": [{ "path": "{roundFolder}/review-correctness.md", "content": "VERDICT: APPROVE\n" }] },
              { "stdout": "Fixtures/stream-json/budget.jsonl", "writeFiles": [{ "path": "{jobFolder}/decision.md", "content": "DECISION: MERGE {jobId}\n" }], "exitCode": 1 }
            ]
            """);

        var build = await RunAsync(scenario, Command(BuildTask));
        var review = await RunAsync(scenario, Command(ReviewTask(1)));
        var approve = await RunAsync(scenario, Command($"Job folder: {_jobFolder}. Worktree: {_worktree}"));
        var extra = await RunAsync(scenario, Command(BuildTask));

        Assert.Equal(File.ReadAllText(Path.Combine(FixtureFolder, "finished.jsonl")), build.Stdout);
        Assert.Equal(File.ReadAllText(Path.Combine(FixtureFolder, "tool-error.jsonl")), review.Stdout);
        Assert.Equal(File.ReadAllText(Path.Combine(FixtureFolder, "budget.jsonl")), approve.Stdout);
        Assert.Equal((0, 0, 1), (build.ExitCode, review.ExitCode, approve.ExitCode));
        Assert.Equal("STATUS: DONE\n", File.ReadAllText(Path.Combine(_jobFolder, "build.md")));
        Assert.Equal("VERDICT: APPROVE\n", File.ReadAllText(Path.Combine(_jobFolder, "round-1", "review-correctness.md")));
        Assert.Equal($"DECISION: MERGE {JobId}\n", File.ReadAllText(Path.Combine(_jobFolder, "decision.md")));
        Assert.Equal("2", Git("rev-list", "--count", "HEAD"));

        // A call past the end of the list fails, and says why.
        Assert.Equal(2, extra.ExitCode);
        Assert.Contains("call 4 but the scenario list has 3", extra.Stderr);
        Assert.Equal(4, Calls(scenario).Count);
    }

    [Fact]
    public async Task Two_reviewers_started_together_take_two_different_scenarios()
    {
        var scenario = Scenario("""
            [
              { "writeFiles": [{ "path": "{roundFolder}/review-a.md", "content": "a" }], "lineDelayMs": 0 },
              { "writeFiles": [{ "path": "{roundFolder}/review-b.md", "content": "b" }] }
            ]
            """);

        var results = await Task.WhenAll(RunAsync(scenario, Command(ReviewTask(2))), RunAsync(scenario, Command(ReviewTask(2))));

        Assert.All(results, r => Assert.Equal(0, r.ExitCode));
        Assert.True(File.Exists(Path.Combine(_jobFolder, "round-2", "review-a.md")));
        Assert.True(File.Exists(Path.Combine(_jobFolder, "round-2", "review-b.md")));
        Assert.Equal(2, Calls(scenario).Select(c => c.ProcessId).Distinct().Count());
    }

    [Fact]
    public async Task A_placeholder_the_task_does_not_give_fails_the_call()
    {
        var scenario = Scenario("""{ "writeFiles": [{ "path": "{roundFolder}/review-a.md", "content": "a" }] }""");

        var result = await RunAsync(scenario, Command(BuildTask));

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("{roundFolder} is used but the task gives no such path", result.Stderr);
    }
}
