using System.CommandLine;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jidota.BranchToPr;
using Jidota.Cli;
using Jidota.Hosts;
using Jidota.Recording;
using Jidota.Spec;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Tests.BranchToPr;

// Ticket 39. `jidota pr collect | open` on a real repository: a bare origin whose path ends with
// github.com/benkemt/demo-app.git (so it reads as a GitHub remote) and a working copy, both built from
// Fixtures/parity/branch-to-pr/repo.json with a fixed author and date, as the recorder of the golden file built them, so
// the commit shas are the same. git really runs; gh is answered from repo.json (its README).
[Trait("Category", "Integration")]
public sealed class BranchToPrTests : IDisposable
{
    private static readonly string Parity = Path.Combine(AppContext.BaseDirectory, "Fixtures", "parity", "branch-to-pr");

    private static readonly JsonElement Repo = JsonDocument.Parse(File.ReadAllText(Path.Combine(Parity, "repo.json"))).RootElement;

    private readonly string _root = Path.GetFullPath(Directory.CreateTempSubdirectory("jidota-pr-").FullName);

    private readonly string _work;

    private readonly string _origin;

    private readonly AnsweringGh _gh = new();

    public BranchToPrTests()
    {
        _work = Path.Combine(_root, "work");
        _origin = Path.Combine(_root, Repo.GetProperty("origin").GetString()!);
        Build();
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal); // git writes its objects read-only
        Directory.Delete(_root, recursive: true);
    }

    private string Data => Path.Combine(_root, "data");

    private string WorkFolder => Path.Combine(_work, ".git", "branch-to-pr", "feature-export");

    [Fact]
    public void Collect_gives_the_json_context_and_copies_of_the_script()
    {
        var golden = Golden();

        var (exit, stdout) = Pr(Sources(), "collect", "feature/export", "main");

        Assert.Equal(golden["exit"]!.GetValue<int>(), exit);
        Assert.Equal(PyJsonText.Dumps(golden["stdout"], ensureAscii: false) + "\n", Normalize(stdout));
        Assert.Equal(PyJsonText.Dumps(golden["context"], ensureAscii: false) + "\n", Normalize(File.ReadAllText(Path.Combine(WorkFolder, "context.json"))));
        var copies = Directory.EnumerateFiles(WorkFolder).Where(f => Path.GetFileName(f) != "context.json").Order(StringComparer.Ordinal)
            .ToDictionary(f => Path.GetFileName(f), f => File.ReadAllText(f).Replace(Environment.NewLine, "\n"));
        Assert.Equal(golden["copies"]!.AsObject().ToDictionary(c => c.Key, c => c.Value!.GetValue<string>()), copies);
        // Work files stay in the git directory: nothing new in the working tree.
        Assert.Equal("", Git(_work, "status", "--porcelain"));
    }

    [Fact]
    public void A_ticket_of_a_jidota_job_is_found_first_with_its_job_and_files()
    {
        var jobId = "004-t2-export-endpoint";
        var jobFolder = Path.Combine(Data, "jidota", "jobs", jobId);
        foreach (var file in new[] { "spec.md", "build.md", "round-1/review-code.md", "round-1/review-security.md", "decision.md" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(jobFolder, file))!);
            File.WriteAllText(Path.Combine(jobFolder, file), "x\n");
        }
        var job = new BranchJob(jobId, "T2 - Export endpoint (#103)", "https://github.com/benkemt/demo-specs/issues/103", $"factory/{jobId}", "needs-human",
            [new JsonObject { ["security"] = "PASS", ["code"] = "CHANGES" }],
            new JsonObject { ["url"] = "https://github.com/benkemt/demo-app/pull/9", ["number"] = 9, ["host"] = "github" });

        var (exit, stdout) = Pr(new TicketSources(new ListedJobSource([job]), "benkemt/demo-specs", null), "collect", "feature/export", "main");

        Assert.Equal(0, exit);
        var t2 = JsonNode.Parse(stdout)!["tickets"]!.AsArray().Single(t => t!["id"]!.GetValue<string>() == "T2")!;
        Assert.Equal("jidota job", t2["found_by"]!.GetValue<string>());
        Assert.Equal(jobId, t2["job"]!["id"]!.GetValue<string>());
        Assert.Equal("needs-human", t2["job"]!["stage"]!.GetValue<string>());
        Assert.Equal("CHANGES", t2["job"]!["rounds"]![0]!["code"]!.GetValue<string>());
        Assert.Equal(9, t2["job"]!["pr"]!["number"]!.GetValue<int>());
        Assert.Equal(["spec.md", "build.md", "round-1/review-code.md", "round-1/review-security.md", "decision.md"],
            t2["job"]!["files"]!.AsObject().Select(f => f.Key));
        Assert.Equal(Path.GetFullPath(Path.Combine(jobFolder, "build.md")).Replace('\\', '/'), t2["job"]!["files"]!["build.md"]!.GetValue<string>());
    }

    [Fact]
    public void A_missing_source_is_skipped_and_the_reason_says_so()
    {
        var (exit, stdout) = Pr(new TicketSources(new NoJobSource(TicketSourcesFromConfig.NoConfig), null, TicketSourcesFromConfig.NoConfig),
            "collect", "feature/export", "main");

        Assert.Equal(0, exit);
        var output = JsonNode.Parse(stdout)!;
        // T1 is still found in specs/; T2 (#103) is not looked up in an issues repository there is none of.
        Assert.Equal(["T1"], output["tickets"]!.AsArray().Select(t => t!["id"]!.GetValue<string>()));
        var t2 = output["unresolved"]!.AsArray().Single(u => u!["subject"]!.GetValue<string>() == "T2 - Export endpoint (#103)")!;
        Assert.Equal("no jidota job, no local ticket, no GitHub repo for the key (jidota jobs not looked in: no config.json: run `jidota init`; " +
                     "issues repository not looked in: no config.json: run `jidota init`)", t2["reason"]!.GetValue<string>());
        Assert.DoesNotContain(_gh.Made, a => a[..2] is ["issue", "view"]);
    }

    [Fact]
    public void No_commit_ahead_of_the_destination_exits_2()
    {
        Git(_work, "branch", "done", "origin/main");

        var (exit, stdout) = Pr(Sources(), "collect", "done", "main");

        Assert.Equal(2, exit);
        Assert.Equal("done has nothing to propose to origin/main: every commit of the source is in it", JsonNode.Parse(stdout)!["error"]!.GetValue<string>());
        Assert.False(Directory.Exists(Path.Combine(_work, ".git", "branch-to-pr", "done")));
    }

    [Fact]
    public void A_merge_that_changes_nothing_exits_2()
    {
        // The work of the branch is already on main, as after a squash-merge: its commits are not, its changes are.
        Git(_work, "checkout", "-q", "-b", "squashed", "origin/main");
        File.WriteAllText(Path.Combine(_work, "squash.txt"), "s\n");
        Git(_work, "add", "squash.txt");
        Git(_work, "commit", "-q", "-m", "Squash work");
        Git(_work, "checkout", "-q", "main");
        Git(_work, "merge", "-q", "--squash", "squashed");
        Git(_work, "commit", "-q", "-m", "Squashed (#5)");
        Git(_work, "push", "-q", "origin", "main");

        var (exit, stdout) = Pr(Sources(), "collect", "squashed", "main");

        Assert.Equal(2, exit);
        Assert.EndsWith("its work is already there (squash-merged?)", JsonNode.Parse(stdout)!["error"]!.GetValue<string>());
    }

    [Fact]
    public void Open_pushes_only_the_source_branch_and_a_second_open_updates_the_pr()
    {
        var mainBefore = Git(_origin, "rev-parse", "main");
        var body = Path.Combine(_root, "body.md");
        File.WriteAllText(body, "## What\nThe export.\n");
        _gh.OpenPr = null;

        var (exit, stdout) = Pr(Sources(), "open", "feature/export", "main", "--title", "Export orders", "--body", body);

        Assert.Equal(0, exit);
        var first = JsonNode.Parse(stdout)!;
        Assert.Equal("feature/export", first["pushed"]!.GetValue<string>());
        Assert.False(first["updated"]!.GetValue<bool>());
        Assert.True(first["draft"]!.GetValue<bool>());
        Assert.Equal(Git(_work, "rev-parse", "feature/export"), Git(_origin, "rev-parse", "feature/export"));
        Assert.Equal(mainBefore, Git(_origin, "rev-parse", "main"));
        var create = _gh.Made.Single(a => a[..2] is ["pr", "create"]);
        Assert.Equal(["pr", "create", "-R", "benkemt/demo-app", "--draft", "--base", "main", "--head", "feature/export", "--title", "Export orders"], create[..11]);
        Assert.Equal("## What\nThe export.\n", _gh.Bodies.Single());

        // The PR now exists: the second open finds it, pushes nothing (origin is up to date) and edits it.
        _gh.OpenPr = "[{\"number\":12,\"url\":\"https://github.com/benkemt/demo-app/pull/12\",\"isDraft\":true,\"title\":\"Export orders\",\"body\":\"x\"}]";
        File.WriteAllText(body, "## What\nThe export, better said.\n");

        (exit, stdout) = Pr(Sources(), "open", "feature/export", "main", "--title", "Export orders as CSV", "--body", body);

        Assert.Equal(0, exit);
        var second = JsonNode.Parse(stdout)!;
        Assert.True(second["updated"]!.GetValue<bool>());
        Assert.Null(second["pushed"]);
        Assert.Equal(12, second["pr"]!["number"]!.GetValue<int>());
        Assert.Single(_gh.Made, a => a[..2] is ["pr", "create"]);
        Assert.Equal(["pr", "edit", "12", "-R", "benkemt/demo-app", "--title", "Export orders as CSV"], _gh.Made.Single(a => a[..2] is ["pr", "edit"])[..7]);
        Assert.Equal(mainBefore, Git(_origin, "rev-parse", "main"));
    }

    [Fact]
    public void A_source_that_diverged_from_origin_is_refused_and_nothing_is_pushed()
    {
        Git(_work, "push", "-q", "origin", "feature/export");
        Git(_work, "reset", "-q", "--hard", "HEAD~1");
        File.WriteAllText(Path.Combine(_work, "other.txt"), "o\n");
        Git(_work, "add", "other.txt");
        Git(_work, "commit", "-q", "-m", "Other");
        var remoteBefore = Git(_origin, "rev-parse", "feature/export");
        var body = Path.Combine(_root, "body.md");
        File.WriteAllText(body, "x\n");

        var (exit, stdout) = Pr(Sources(), "open", "feature/export", "main", "--title", "T", "--body", body);

        Assert.Equal(1, exit);
        Assert.StartsWith("feature/export and origin/feature/export have diverged (1 local, 1 remote commits)", JsonNode.Parse(stdout)!["error"]!.GetValue<string>());
        Assert.Equal(remoteBefore, Git(_origin, "rev-parse", "feature/export"));
    }

    // --- helpers ---------------------------------------------------------------------------------------------------------

    private TicketSources Sources() => new(new ListedJobSource([]), Repo.GetProperty("issuesRepository").GetString(), null);

    // The golden file with the labels of the sources that replaced the board and ~/.claude/spec-factory.json (ticket 39).
    private static JsonObject Golden() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(Parity, "golden", "collect.json"))
            .Replace("~/.claude/spec-factory.json repo", "config.json issues repository")
            .Replace("no board job, no local ticket", "no jidota job, no local ticket"))!.AsObject();

    private string Normalize(string text) => text.Replace(Environment.NewLine, "\n").Replace(_root.Replace('\\', '/'), "<root>");

    private (int Exit, string Stdout) Pr(TicketSources sources, params string[] args)
    {
        var output = new StringWriter();
        var runner = new RoutingRunner(new ProcessRunner(NullLogger<ProcessRunner>.Instance), _gh);
        var services = new PrServices(() => runner, () => new JidotaPaths(Data), _work)
        {
            Sources = _ => sources,
            Masker = (_, _) => Task.FromResult<ISecretMasker>(SecretSet.Empty),
            RetryOptions = new CliRetryOptions { BaseDelay = TimeSpan.FromMilliseconds(1) },
        };
        var root = new RootCommand { PrCommand.Create(services) };
        var exit = JidotaCommand.Invoke(root, ["pr", .. args], new InvocationConfiguration { Output = output, Error = new StringWriter() });
        return (exit, output.ToString());
    }

    private void Build()
    {
        Git(_root, "init", "-q", "--bare", "--initial-branch=main", _origin);
        Git(_root, "init", "-q", "--initial-branch=main", _work);
        Git(_work, "remote", "add", "origin", _origin.Replace('\\', '/'));
        foreach (var step in Repo.GetProperty("steps").EnumerateArray())
        {
            if (step.TryGetProperty("files", out var files))
                foreach (var file in files.EnumerateObject())
                {
                    var path = Path.Combine(_work, file.Name);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllBytes(path, System.Text.Encoding.UTF8.GetBytes(file.Value.GetString()!));
                }
            if (step.TryGetProperty("commit", out var message))
            {
                Git(_work, "add", "-A");
                Git(_work, "commit", "-q", "-m", message.GetString()!);
            }
            if (step.TryGetProperty("git", out var git))
                Git(_work, [.. git.EnumerateArray().Select(a => a.GetString()!)]);
        }
    }

    // git with the fixed author, committer and date of the recorder, so the commits have its shas.
    private static string Git(string cwd, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in (string[])["-c", "commit.gpgsign=false", "-c", "core.autocrlf=false", .. args])
            start.ArgumentList.Add(arg);
        foreach (var (name, value) in new[] { ("NAME", "Demo"), ("EMAIL", "demo@example.com"), ("DATE", "2026-12-08T10:00:00+00:00") })
        {
            start.Environment[$"GIT_AUTHOR_{name}"] = value;
            start.Environment[$"GIT_COMMITTER_{name}"] = value;
        }
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {stderr}");
        return stdout.Result.Trim();
    }

    // git runs for real; gh goes to the fake.
    private sealed class RoutingRunner(IProcessRunner real, IProcessRunner gh) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default) =>
            request.FileName == "gh" ? gh.RunAsync(request, cancellationToken) : real.RunAsync(request, cancellationToken);
    }

    // gh as repo.json answers it, plus the pull request calls of open.
    private sealed class AnsweringGh : IProcessRunner
    {
        private readonly Dictionary<string, string> _answers = Repo.GetProperty("gh").EnumerateArray()
            .ToDictionary(a => string.Join('\x1f', a.GetProperty("argv").EnumerateArray().Select(x => x.GetString())), a => a.GetProperty("stdout").GetString()!);

        /// <summary>What <c>gh pr list</c> answers; <c>null</c>: the answer of repo.json.</summary>
        public string? OpenPr { get; set; } = "unset";

        public List<string[]> Made { get; } = [];

        public List<string> Bodies { get; } = [];

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            string[] argv = [.. request.Arguments];
            Made.Add(argv);
            if (Array.IndexOf(argv, "--body-file") is var at and >= 0)
                Bodies.Add(File.ReadAllText(argv[at + 1]));
            var stdout = argv switch
            {
                ["pr", "list", ..] when OpenPr != "unset" => OpenPr ?? "[]",
                ["pr", "create", ..] => "https://github.com/benkemt/demo-app/pull/12\n",
                ["pr", "edit", ..] => "https://github.com/benkemt/demo-app/pull/12\n",
                _ => _answers.TryGetValue(string.Join('\x1f', argv), out var answer) ? answer : null,
            };
            Assert.True(stdout is not null, $"unexpected call: gh {string.Join(' ', argv)}");
            return Task.FromResult(new ProcessResult(0, stdout!, ""));
        }
    }
}
