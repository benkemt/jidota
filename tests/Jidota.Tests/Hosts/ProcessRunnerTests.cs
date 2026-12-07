using System.Diagnostics;
using System.Text.Json;
using Jidota.Hosts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Jidota.Tests.Hosts;

// Ticket 07. The child process is tests/Jidota.ProcessHelper, started as `dotnet <helper.dll> <mode>`.
[Trait("Category", "Integration")]
public sealed class ProcessRunnerTests : IDisposable
{
    private static readonly string Helper = Path.Combine(AppContext.BaseDirectory, "Jidota.ProcessHelper.dll");
    private readonly string _folder = Directory.CreateTempSubdirectory("jidota-runner-").FullName;
    private readonly ListLogger<ProcessRunner> _logger = new();

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private ProcessRunner Runner => new(_logger);

    [Theory]
    [InlineData("a b \"c\"; d & e | f > g")]
    [InlineData("--upload-pack=x $(whoami) `id` %PATH% ^& 'q'")]
    [InlineData("back\\slash\\\" end\\")]
    [InlineData("")]
    public async Task An_argument_with_spaces_quotes_and_shell_characters_arrives_unchanged(string value)
    {
        var result = await Runner.RunAsync(new ProcessRequest("dotnet", [Helper, "args", value, "next"]));

        Assert.Equal(0, result.ExitCode);
        var received = result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<string>(line.TrimEnd('\r'))!)
            .ToArray();
        Assert.Equal([value, "next"], received);
    }

    [Fact]
    public async Task Timeout_kills_the_whole_tree()
    {
        var pids = Path.Combine(_folder, "pids");

        var result = await Runner.RunAsync(new ProcessRequest("dotnet", [Helper, "tree", pids]) { Timeout = TimeSpan.FromSeconds(10) });

        Assert.True(result.TimedOut);
        Assert.False(result.Succeeded);
        await AssertAllExited(ReadPids(pids));
    }

    [Fact]
    public async Task Cancellation_kills_the_whole_tree()
    {
        var pids = Path.Combine(_folder, "pids");
        using var cancel = new CancellationTokenSource();

        var run = Runner.RunAsync(new ProcessRequest("dotnet", [Helper, "tree", pids]), cancel.Token);
        await WaitFor(() => File.Exists(pids));
        var started = ReadPids(pids);
        Assert.All(started, pid => Assert.False(Process.GetProcessById(pid).HasExited));
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await AssertAllExited(started);
    }

    // Ticket 18: claude -p output is handed over line by line, as it arrives.
    [Fact]
    public async Task With_a_line_consumer_every_stdout_line_is_handed_over_in_order()
    {
        var lines = new List<string>();

        var result = await Runner.RunAsync(new ProcessRequest("dotnet", [Helper, "args", "one", "two", "three"])
        {
            OnStdoutLine = line =>
            {
                lines.Add(line);
                return Task.CompletedTask;
            },
        });

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["\"one\"", "\"two\"", "\"three\""], lines);
        Assert.Equal("", result.Stdout);
    }

    [Fact]
    public async Task A_line_consumer_that_fails_kills_the_tree_and_its_exception_comes_out()
    {
        // FakeClaude prints its lines then hangs: only the failure of the consumer can end it.
        var scenario = Path.Combine(_folder, "scenario.json");
        File.WriteAllText(scenario, """{ "stdout": "Fixtures/stream-json/finished.jsonl", "hang": true }""");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Runner.RunAsync(
            new ProcessRequest(Agents.FakeClaudeTests.Executable, ["-p", "task"])
            {
                Environment = new Dictionary<string, string?> { ["FAKE_CLAUDE_SCENARIO"] = scenario },
                Timeout = TimeSpan.FromSeconds(60),
                OnStdoutLine = _ => throw new InvalidOperationException("database down"),
            }));

        Assert.Equal("database down", failure.Message);
        var calls = JsonDocument.Parse(File.ReadAllText(scenario + ".argv.json")).RootElement;
        await AssertAllExited([calls[0].GetProperty("processId").GetInt32()]);
    }

    [Fact]
    public async Task A_command_is_logged_with_its_arguments_never_its_output()
    {
        await Runner.RunAsync(new ProcessRequest("dotnet", [Helper, "output"]));

        var entry = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Debug, entry.Level);
        Assert.Contains("dotnet", entry.Message);
        Assert.Contains(Helper, entry.Message);
        Assert.Contains("output", entry.Message);
        Assert.DoesNotContain("OUTPUT-MARKER", entry.Message);
    }

    [Fact]
    public async Task Output_exit_code_working_folder_and_environment()
    {
        var result = await Runner.RunAsync(new ProcessRequest("dotnet", [Helper, "output"]));
        Assert.Equal(new ProcessResult(0, "OUTPUT-MARKER-STDOUT" + Environment.NewLine, "OUTPUT-MARKER-STDERR" + Environment.NewLine), result);

        var failed = await Runner.RunAsync(new ProcessRequest("dotnet", [Helper, "nope"]));
        Assert.Equal(2, failed.ExitCode);

        var git = await Runner.RunAsync(new ProcessRequest("git", ["rev-parse", "--show-toplevel"]) { WorkingDirectory = _folder });
        Assert.NotEqual(0, git.ExitCode); // a temporary folder is no repository: the working folder was used

        var env = await Runner.RunAsync(new ProcessRequest("git", ["var", "GIT_AUTHOR_IDENT"])
        {
            Environment = new Dictionary<string, string?> { ["GIT_AUTHOR_NAME"] = "Jidota Test", ["GIT_AUTHOR_EMAIL"] = "test@example.invalid" },
        });
        Assert.StartsWith("Jidota Test <test@example.invalid>", env.Stdout);
    }

    [Fact]
    public async Task A_missing_executable_is_an_error_naming_it()
    {
        var error = await Assert.ThrowsAsync<ProcessStartException>(
            () => Runner.RunAsync(new ProcessRequest("jidota-no-such-tool", [])));

        Assert.Equal("'jidota-no-such-tool' not found on PATH", error.Message);
    }

    [SkippableFact]
    public void A_batch_file_is_never_started_on_Windows()
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        var batch = Path.Combine(_folder, "tool.cmd");
        File.WriteAllText(batch, "@echo off");

        var error = Assert.Throws<ProcessStartException>(() => ExecutableLookup.Resolve(batch));
        Assert.Contains("cmd.exe", error.Message);
    }

    [SkippableFact]
    public void Az_cmd_starts_its_python_on_Windows()
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        Directory.CreateDirectory(Path.Combine(_folder, "wbin"));
        var azCmd = Path.Combine(_folder, "wbin", "az.cmd");
        File.WriteAllText(azCmd, "@echo off");
        File.WriteAllText(Path.Combine(_folder, "python.exe"), "");

        var resolved = ExecutableLookup.Resolve(azCmd);

        Assert.Equal(Path.Combine(_folder, "python.exe"), resolved.Path);
        Assert.Equal(["-IBm", "azure.cli"], resolved.LeadingArguments);
    }

    [SkippableFact]
    public async Task The_installed_az_runs_without_a_shell()
    {
        Skip.If(FindOnPath("az") is null, "az is not installed");

        var result = await Runner.RunAsync(new ProcessRequest("az", ["version", "-o", "json"])
        {
            Environment = new Dictionary<string, string?> { ["AZURE_CORE_COLLECT_TELEMETRY"] = "false" },
            Timeout = TimeSpan.FromMinutes(2),
        });

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("azure-cli", result.Stdout);
    }

    private static string? FindOnPath(string name)
    {
        try
        {
            return ExecutableLookup.Resolve(name).Path;
        }
        catch (ProcessStartException)
        {
            return null;
        }
    }

    private static int[] ReadPids(string file)
    {
        Assert.True(File.Exists(file), "the child had not started its grandchild");
        return [.. File.ReadAllText(file).Split(' ').Select(int.Parse)];
    }

    private static async Task AssertAllExited(int[] pids)
    {
        // Kill(entireProcessTree) waits for the root only: give the descendants a moment to go.
        await WaitFor(() => pids.All(HasExited));
        Assert.All(pids, pid => Assert.True(HasExited(pid), $"process {pid} is still running"));
    }

    private static bool HasExited(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true; // no such process
        }
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(50);
    }
}

[Trait("Category", "Unit")]
public class ProcessRunnerRetryTests
{
    private static readonly ProcessRequest Request = new("gh", ["api", "user"]);
    private static readonly ProcessResult Ok = new(0, "{}", "");
    private static readonly ProcessResult ServerError = new(1, "", "gh: Server Error (HTTP 502)\n");

    private readonly IProcessRunner _runner = Substitute.For<IProcessRunner>();
    private readonly ListLogger<CliRetry> _logger = new();

    private CliRetry Retry => new(_runner, _logger, new CliRetryOptions { BaseDelay = TimeSpan.Zero });

    private void Returns(ProcessResult first, params ProcessResult[] next) =>
        _runner.RunAsync(Arg.Any<ProcessRequest>(), Arg.Any<CancellationToken>()).Returns(first, next);

    [Fact]
    public async Task A_transient_failure_twice_then_success_gives_3_calls_and_success()
    {
        Returns(ServerError, ServerError, Ok);

        var outcome = await Retry.RunAsync(Request);

        Assert.True(outcome.Succeeded);
        Assert.Same(Ok, outcome.Result);
        await _runner.ReceivedWithAnyArgs(3).RunAsync(default!, default);
        Assert.Equal(2, _logger.Entries.Count(e => e.Level == LogLevel.Warning));
    }

    [Fact]
    public async Task Three_transient_failures_give_Transient_after_3_calls()
    {
        Returns(ServerError, ServerError, ServerError, Ok);

        var outcome = await Retry.RunAsync(Request);

        Assert.Equal(new CliFailure(CliFailureKind.Transient, "gh: Server Error (HTTP 502)"), outcome.Failure);
        await _runner.ReceivedWithAnyArgs(3).RunAsync(default!, default);
    }

    [Fact]
    public async Task A_timeout_is_retried()
    {
        Returns(new ProcessResult(-1, "", "", TimedOut: true), Ok);

        Assert.True((await Retry.RunAsync(Request)).Succeeded);
        await _runner.ReceivedWithAnyArgs(2).RunAsync(default!, default);
    }

    [Theory]
    [InlineData("gh: Bad credentials (HTTP 401)", nameof(CliFailureKind.AccessDenied))]
    [InlineData("gh: Resource not accessible (HTTP 403)", nameof(CliFailureKind.AccessDenied))]
    [InlineData("gh: Not Found (HTTP 404)", nameof(CliFailureKind.NotFound))]
    [InlineData("fatal: Needed a single revision", nameof(CliFailureKind.Failed))]
    public async Task Other_failures_give_1_call(string stderr, string kind)
    {
        Returns(new ProcessResult(1, "", stderr), Ok);

        var outcome = await Retry.RunAsync(Request);

        Assert.Equal(new CliFailure(Enum.Parse<CliFailureKind>(kind), stderr), outcome.Failure);
        await _runner.ReceivedWithAnyArgs(1).RunAsync(default!, default);
    }

    [Fact]
    public async Task The_retry_warning_names_the_command_not_its_output()
    {
        Returns(new ProcessResult(1, "secret-stdout", "gh: Server Error (HTTP 502) secret-stderr"), Ok);

        await Retry.RunAsync(Request);

        var warning = Assert.Single(_logger.Entries);
        Assert.Contains("gh", warning.Message);
        Assert.DoesNotContain("secret", warning.Message);
    }

    [Fact]
    public async Task A_missing_executable_is_not_retried()
    {
        _runner.RunAsync(Arg.Any<ProcessRequest>(), Arg.Any<CancellationToken>())
            .Returns<ProcessResult>(_ => throw new ProcessStartException("'gh' not found on PATH"));

        await Assert.ThrowsAsync<ProcessStartException>(() => Retry.RunAsync(Request));
        await _runner.ReceivedWithAnyArgs(1).RunAsync(default!, default);
    }
}

[Trait("Category", "Unit")]
public class ProcessRunnerErrorPatternTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli-errors");

    public static TheoryData<string, string> Samples => new()
    {
        { "gh-s500", nameof(CliFailureKind.Transient) },
        { "gh-s502", nameof(CliFailureKind.Transient) },
        { "gh-s403rl", nameof(CliFailureKind.Transient) },
        { "gh-s429", nameof(CliFailureKind.Transient) },
        { "gh-refused", nameof(CliFailureKind.Transient) },
        { "gh-nohost", nameof(CliFailureKind.Transient) },
        { "gh-s401", nameof(CliFailureKind.AccessDenied) },
        { "gh-s403", nameof(CliFailureKind.AccessDenied) },
        { "gh-s404", nameof(CliFailureKind.NotFound) },
        { "gh-graphql-notfound", nameof(CliFailureKind.NotFound) },
        { "gh-other", nameof(CliFailureKind.Failed) },
        { "az-s502", nameof(CliFailureKind.Transient) },
        { "az-s429e", nameof(CliFailureKind.Transient) },
        { "az-refused", nameof(CliFailureKind.Transient) },
        { "az-nohost", nameof(CliFailureKind.Transient) },
        { "az-s401e", nameof(CliFailureKind.AccessDenied) },
        { "az-s403e", nameof(CliFailureKind.AccessDenied) },
        { "az-s404e", nameof(CliFailureKind.NotFound) },
        { "az-404-real", nameof(CliFailureKind.NotFound) },
        { "az-json-body", nameof(CliFailureKind.Failed) },
        { "git-s502", nameof(CliFailureKind.Transient) },
        { "git-refused", nameof(CliFailureKind.Transient) },
        { "git-nohost", nameof(CliFailureKind.Transient) },
        { "git-ssh-nohost", nameof(CliFailureKind.Transient) },
        { "git-s401", nameof(CliFailureKind.AccessDenied) },
        { "git-s403", nameof(CliFailureKind.AccessDenied) },
        { "git-ssh-denied", nameof(CliFailureKind.AccessDenied) },
        { "git-s404", nameof(CliFailureKind.NotFound) },
        { "git-other", nameof(CliFailureKind.Failed) },
    };

    private static string Sample(string name) => File.ReadAllText(Path.Combine(Folder, name + ".txt"));

    [Theory]
    [MemberData(nameof(Samples))]
    public void A_recorded_sample_is_classified(string sample, string kind)
    {
        Assert.Equal(Enum.Parse<CliFailureKind>(kind), CliErrors.Classify(new ProcessResult(1, "", Sample(sample))));
    }

    [Fact]
    public void Every_pattern_has_a_recorded_sample_and_every_sample_is_in_the_table_above()
    {
        var names = Samples.Select(row => (string)row[0]).ToHashSet();
        Assert.Equal(
            Directory.GetFiles(Folder, "*.txt").Select(Path.GetFileNameWithoutExtension).Order(),
            names.Order());

        var matched = names.Select(name => CliErrors.Match(Sample(name))?.Name).ToHashSet();
        Assert.All(CliErrors.Table, row => Assert.Contains(row.Name, matched));
    }

    [Fact]
    public void Success_is_no_failure_and_a_timeout_is_transient()
    {
        Assert.Null(CliErrors.Classify(new ProcessResult(0, "", "gh: Not Found (HTTP 404)")));
        Assert.Equal(CliFailureKind.Transient, CliErrors.Classify(new ProcessResult(-1, "", "", TimedOut: true)));
    }
}

/// <summary>An <see cref="ILogger{T}"/> that keeps every entry, at every level.</summary>
internal sealed class ListLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NullLogger.Instance.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Entries)
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
