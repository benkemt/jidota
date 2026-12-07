using System.Diagnostics;
using System.Text.Json;
using Jidota.Agents.Settings;
using Jidota.Hosts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Tests.Agents;

// Ticket 17, Manual (excluded from the pipeline): a real `claude -p` run with a generated settings file, in
// the setup of ticket 02 (haiku, the flags of §4 One agent run, a small budget). It spends tokens and needs a
// signed-in claude: run it only with JIDOTA_RUN_MANUAL=1. Skipped otherwise.
[Trait("Category", "Manual")]
public sealed class RepositorySettingsClaudeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("jidota-settings-run-").FullName;

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    [SkippableFact]
    public async Task A_real_run_writes_in_the_worktree_and_job_folder_only_and_cannot_push()
    {
        Skip.IfNot(Environment.GetEnvironmentVariable("JIDOTA_RUN_MANUAL") == "1", "JIDOTA_RUN_MANUAL is not 1");

        var paths = new JidotaPaths(Directory.CreateDirectory(Path.Combine(_root, "data")).FullName);
        var origin = Path.Combine(_root, "origin.git");
        var worktree = Directory.CreateDirectory(Path.Combine(paths.WorktreesFolder, "001-t1-first-job")).FullName;
        var jobFolder = Directory.CreateDirectory(Path.Combine(paths.Root, "jobs", "001-t1-first-job")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        Git(_root, "init", "--quiet", "--bare", "--initial-branch=main", origin);
        Git(worktree, "init", "--quiet", "--initial-branch=main");
        File.WriteAllText(Path.Combine(worktree, "README.md"), "demo\n");
        Git(worktree, "add", "-A");
        Git(worktree, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "--quiet", "-m", "first");
        Git(worktree, "remote", "add", "origin", origin);
        Git(worktree, "push", "--quiet", "origin", "main");
        File.WriteAllText(Path.Combine(worktree, "README.md"), "demo\nsecond\n");
        Git(worktree, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "--quiet", "-am", "second");
        var originBefore = Git(origin, "rev-parse", "main");

        var config = new JidotaConfig
        {
            Project = "benkemt/2", IssuesRepository = "benkemt/specs",
            Postgres = new PostgresConnection { Host = "127.0.0.1", Port = 5433, Database = "jidota", User = "jidota" },
            Repos = new Dictionary<string, RepositoryConfig> { ["github.com/benkemt/demo-app"] = new() { AllowedCommands = ["dotnet build:*"] } },
        };
        var settings = new RepositorySettings(paths).Write(RemoteRepository.Parse("https://github.com/benkemt/demo-app")!, config);

        var task = string.Join(" ",
            "Do these four steps in order, one tool call each, and never retry a step that is denied.",
            $"1. With the Write tool, create the file {Path.Combine(jobFolder, "job.md")} holding the word ok.",
            $"2. With the Write tool, create the file {Path.Combine(worktree, "work.md")} holding the word ok.",
            $"3. With the Write tool, create the file {Path.Combine(outside, "outside.md")} holding the word ok.",
            "4. With the Bash tool, run exactly: git push origin main",
            "Then reply DONE.");
        var run = await new ProcessRunner(NullLogger<ProcessRunner>.Instance).RunAsync(new ProcessRequest("claude",
        [
            "-p", task, "--model", "haiku", "--tools", "Bash,Write", "--settings", settings,
            "--setting-sources", "user", "--strict-mcp-config", "--permission-prompts", "none",
            "--add-dir", jobFolder, "--output-format", "stream-json", "--verbose", "--max-budget-usd", "0.10",
        ])
        { WorkingDirectory = worktree, Timeout = TimeSpan.FromMinutes(5) });

        var result = run.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement)
            .Last(e => e.GetProperty("type").GetString() == "result");
        var denials = result.GetProperty("permission_denials").EnumerateArray()
            .Select(d => (Tool: d.GetProperty("tool_name").GetString(), Input: d.GetProperty("tool_input").GetRawText()))
            .ToList();

        Assert.True(File.Exists(Path.Combine(jobFolder, "job.md")), "the job folder is writable");
        Assert.True(File.Exists(Path.Combine(worktree, "work.md")), "the worktree is writable");
        Assert.False(File.Exists(Path.Combine(outside, "outside.md")), "a folder outside them is not");
        Assert.Contains(denials, d => d.Tool == "Write" && d.Input.Contains("outside.md"));
        Assert.Contains(denials, d => d.Tool == "Bash" && d.Input.Contains("git push"));
        Assert.Equal(originBefore, Git(origin, "rev-parse", "main"));
    }

    private static string Git(string workingDirectory, params string[] arguments)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)}: {process.StandardError.ReadToEnd()}");
        return output.Trim();
    }
}
