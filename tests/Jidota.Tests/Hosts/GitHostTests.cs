using Jidota.Hosts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Tests.Hosts;

// Ticket 08. Real git on temporary folders: a bare repository as origin with a main branch, named
// <tmp>/remote/github.com/owner/repo.git so that it is a code_repo the git host accepts (ticket 06).
[Trait("Category", "Integration")]
public sealed class GitHostTests : IDisposable
{
    private const string JobId = "001-t1-first-job";
    private const string Branch = "factory/" + JobId;

    private readonly string _root = Directory.CreateTempSubdirectory("jidota-git-").FullName;
    private readonly RecordingRunner _runner = new(new ProcessRunner(NullLogger<ProcessRunner>.Instance));
    private readonly string _origin;
    private readonly string _seed;
    private readonly string _codeRepo;
    private readonly GitFolders _folders;
    private readonly GitHost _git;

    public GitHostTests()
    {
        _origin = Path.Combine(_root, "remote", "github.com", "owner", "repo.git");
        _seed = Path.Combine(_root, "seed");
        // The form a ticket gives: forward slashes, which git accepts on Windows too.
        _codeRepo = _origin.Replace('\\', '/');

        var paths = new JidotaPaths(Path.Combine(_root, "data"));
        _folders = new GitFolders(paths.DefaultClonesFolder, paths.WorktreesFolder);
        var retry = new CliRetry(_runner, NullLogger<CliRetry>.Instance, new CliRetryOptions { BaseDelay = TimeSpan.FromMilliseconds(10) });
        _git = new GitHost(_runner, retry, _folders);

        Raw(_root, "init", "--bare", "--initial-branch=main", _origin);
        Raw(_root, "init", "--initial-branch=main", _seed);
        Raw(_seed, "remote", "add", "origin", _codeRepo);
        File.WriteAllText(Path.Combine(_seed, "README.md"), "seed\n");
        Raw(_seed, "add", "README.md");
        Commit(_seed, "first");
        Raw(_seed, "push", "origin", "main");
        _runner.Requests.Clear();
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal); // git writes its objects read-only
        Directory.Delete(_root, recursive: true);
    }

    private string Clone => Path.Combine(_folders.ClonesFolder, "github.com", "owner", "repo");

    private string Worktree => Path.Combine(_folders.WorktreesFolder, JobId);

    [Fact]
    public async Task Clone_fetch_and_worktree_from_origin_main()
    {
        Assert.True((await _git.CloneOrFetchAsync(_codeRepo)).Succeeded);
        Assert.Equal(Clone, _git.ClonePath(_codeRepo));
        Assert.True(File.Exists(Path.Combine(Clone, "README.md")));

        // A commit arrives on origin after the clone: the fetch brings it.
        File.WriteAllText(Path.Combine(_seed, "second.txt"), "2\n");
        Raw(_seed, "add", "second.txt");
        Commit(_seed, "second");
        Raw(_seed, "push", "origin", "main");
        var originMain = Raw(_seed, "rev-parse", "HEAD");
        Assert.True((await _git.CloneOrFetchAsync(_codeRepo)).Succeeded);

        Assert.True(await _git.StartBranchExistsAsync(_codeRepo, "main"));
        Assert.False(await _git.StartBranchExistsAsync(_codeRepo, "missing"));

        Assert.True((await _git.AddWorktreeAsync(_codeRepo, "main", JobId)).Succeeded);
        // --no-checkout: the worktree has no file before it is filled.
        Assert.False(File.Exists(Path.Combine(Worktree, "README.md")));
        Assert.True((await _git.FillWorktreeAsync(JobId)).Succeeded);

        Assert.True(File.Exists(Path.Combine(Worktree, "second.txt")));
        Assert.Equal(Branch, Raw(Worktree, "branch", "--show-current"));
        Assert.Equal(originMain, Raw(Worktree, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task Each_operation_runs_the_command_of_the_ticket()
    {
        await _git.CloneAsync(_codeRepo);
        await _git.FetchAsync(_codeRepo);
        await _git.StartBranchExistsAsync(_codeRepo, "main");
        await _git.AddWorktreeAsync(_codeRepo, "main", JobId);
        await _git.FillWorktreeAsync(JobId);
        await _git.StartingCommitAsync(JobId);
        await _git.ChangesAsync("main", JobId);
        await _git.PushAsync(JobId);
        await _git.UncommittedChangesAsync(JobId);
        await _git.RemoveWorktreeAsync(_codeRepo, JobId);

        string[][] expected =
        [
            ["clone", "--", _codeRepo, Clone],
            ["-C", Clone, "fetch", "origin"],
            ["-C", Clone, "rev-parse", "--verify", "--quiet", "refs/remotes/origin/main"],
            ["-C", Clone, "worktree", "add", "--no-checkout", "-b", Branch, Worktree, "origin/main"],
            ["-C", Worktree, "reset", "--hard", "-q"],
            ["-C", Worktree, "rev-parse", "HEAD"],
            ["-C", Worktree, "status", "--porcelain"],
            ["-C", Worktree, "diff", $"origin/main...{Branch}"],
            ["-C", Worktree, "diff", "--stat", $"origin/main...{Branch}"],
            ["-C", Worktree, "log", "--format=%H%x09%s", $"origin/main..{Branch}"],
            ["-C", Worktree, "push", "-u", "origin", Branch],
            ["-C", Worktree, "status", "--porcelain", "--untracked-files=no"],
            ["-C", Clone, "worktree", "remove", Worktree],
            ["-C", Clone, "worktree", "prune"],
        ];
        Assert.All(_runner.Requests, request => Assert.Equal("git", request.FileName));
        Assert.Equal(expected.Select(a => string.Join(" | ", a)), _runner.Requests.Select(r => string.Join(" | ", r.Arguments)));
        // Invariant 9: every command runs from the clone or the worktree, never --force.
        Assert.All(_runner.Requests, request => Assert.StartsWith(Path.Combine(_root, "data", "jidota"), request.WorkingDirectory));
        Assert.DoesNotContain(_runner.Requests.SelectMany(r => r.Arguments), argument => argument.StartsWith("--force") || argument == "-f");
    }

    [Fact]
    public async Task Starting_commit_is_clean_after_fill_and_dirty_after_writing_a_tracked_file()
    {
        await CreateWorktree();

        var clean = await _git.StartingCommitAsync(JobId);
        Assert.True(clean.Clean);
        Assert.Equal(Raw(Worktree, "rev-parse", "HEAD"), clean.Head);
        Assert.Empty(await _git.UncommittedChangesAsync(JobId));

        File.WriteAllText(Path.Combine(Worktree, "README.md"), "changed\n");

        var dirty = await _git.StartingCommitAsync(JobId);
        Assert.False(dirty.Clean);
        Assert.Equal(clean.Head, dirty.Head);
        Assert.Equal([" M README.md"], await _git.UncommittedChangesAsync(JobId));
    }

    [Fact]
    public async Task Push_creates_the_job_branch_and_leaves_main_unchanged()
    {
        await CreateWorktree();
        var originMain = Raw(_origin, "rev-parse", "refs/heads/main");
        File.WriteAllText(Path.Combine(Worktree, "change.txt"), "job\n");
        Raw(Worktree, "add", "change.txt");
        Commit(Worktree, "T1 - First job (#1)");
        var head = Raw(Worktree, "rev-parse", "HEAD");

        var changes = await _git.ChangesAsync("main", JobId);
        Assert.Contains("+job", changes.Diff);
        Assert.Contains("change.txt", changes.DiffStat);
        Assert.Equal([new JobCommit(head, "T1 - First job (#1)")], changes.Commits);

        Assert.True((await _git.PushAsync(JobId)).Succeeded);

        Assert.Equal(head, Raw(_origin, "rev-parse", $"refs/heads/{Branch}"));
        Assert.Equal(originMain, Raw(_origin, "rev-parse", "refs/heads/main"));
        Assert.Equal([Branch, "main"], Raw(_origin, "for-each-ref", "--format=%(refname:short)", "refs/heads").Split('\n').Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task Remove_keeps_a_worktree_with_an_uncommitted_change_and_removes_a_clean_one()
    {
        await CreateWorktree();
        File.WriteAllText(Path.Combine(Worktree, "README.md"), "changed\n");

        var kept = await _git.RemoveWorktreeAsync(_codeRepo, JobId);

        Assert.False(kept.Removed);
        Assert.Contains("modified or untracked files", kept.Reason);
        Assert.Equal("changed\n", File.ReadAllText(Path.Combine(Worktree, "README.md")));

        Raw(Worktree, "checkout", "--", "README.md");
        var removed = await _git.RemoveWorktreeAsync(_codeRepo, JobId);

        Assert.True(removed.Removed);
        Assert.Null(removed.Reason);
        Assert.False(Directory.Exists(Worktree));
        Assert.DoesNotContain(JobId, Raw(Clone, "worktree", "list"));
        // The branch is kept (cancel keeps it, §4).
        Assert.Equal(Branch, Raw(Clone, "branch", "--list", Branch).TrimStart('*', '+', ' '));
    }

    [SkippableFact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")] // Skip.IfNot below is the guard
    public async Task Fill_failure_returns_the_git_message()
    {
        // A read-only folder stops git on Linux only (the ticket's case); root writes in it anyway.
        Skip.IfNot(OperatingSystem.IsLinux(), "the read-only folder case is checked on Linux");
        Skip.If(Environment.UserName == "root", "root writes in a read-only folder");

        await _git.CloneOrFetchAsync(_codeRepo);
        Assert.True((await _git.AddWorktreeAsync(_codeRepo, "main", JobId)).Succeeded);
        File.SetUnixFileMode(Worktree, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var fill = await _git.FillWorktreeAsync(JobId);

            Assert.False(fill.Succeeded);
            Assert.Contains("README.md", fill.Failure!.Message);
            Assert.Contains("Permission denied", fill.Failure.Message);
        }
        finally
        {
            File.SetUnixFileMode(Worktree, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task A_code_repo_starting_with_a_dash_is_a_repository_never_an_option()
    {
        var marker = Path.Combine(_root, "marker");
        var codeRepo = $"--upload-pack=touch {marker.Replace('\\', '/')} github.com/owner/repo";

        var outcome = await _git.CloneAsync(codeRepo);

        // git names it as the repository it cannot reach ("repository '--upload-pack=…' does not
        // exist" on Linux, "strange hostname '--upload-pack=…'" on Windows); read as an option, it
        // would say "You must specify a repository to clone".
        Assert.False(outcome.Succeeded);
        Assert.Contains("'--upload-pack=touch", outcome.Failure!.Message);
        Assert.False(File.Exists(marker));
    }

    [Theory]
    [InlineData("main")]
    [InlineData("factory/001-t1-x")]
    [InlineData("../001-t1-x")]
    [InlineData("001-t1-x --force")]
    [InlineData("")]
    public async Task Push_refuses_anything_but_a_job_id(string value)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _git.PushAsync(value));
        Assert.Empty(_runner.Requests);
    }

    [Theory]
    [InlineData("-x")]
    [InlineData("--upload-pack=x")]
    [InlineData("a..b")]
    public async Task An_invalid_start_branch_is_refused_before_git_runs(string startBranch)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _git.AddWorktreeAsync(_codeRepo, startBranch, JobId));
        await Assert.ThrowsAsync<ArgumentException>(() => _git.StartBranchExistsAsync(_codeRepo, startBranch));
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public void An_unknown_host_is_refused()
    {
        Assert.Throws<ArgumentException>(() => _git.ClonePath("https://example.com/owner/repo.git"));
    }

    private async Task CreateWorktree()
    {
        Assert.True((await _git.CloneOrFetchAsync(_codeRepo)).Succeeded);
        Assert.True((await _git.AddWorktreeAsync(_codeRepo, "main", JobId)).Succeeded);
        Assert.True((await _git.FillWorktreeAsync(JobId)).Succeeded);
    }

    // Test-side git, outside the host under test: identity and signing set per command, so the
    // tests need nothing but git on the machine.
    private string Raw(string folder, params string[] arguments)
    {
        var result = new ProcessRunner(NullLogger<ProcessRunner>.Instance)
            .RunAsync(new ProcessRequest("git", ["-C", folder, .. arguments]))
            .GetAwaiter().GetResult();
        Assert.True(result.Succeeded, $"git {string.Join(' ', arguments)}: {result.Stderr}");
        return result.Stdout.Trim().Replace("\r", "");
    }

    private void Commit(string folder, string message) =>
        Raw(folder, "-c", "user.name=jidota tests", "-c", "user.email=tests@jidota.invalid", "-c", "commit.gpgsign=false",
            "commit", "-q", "-m", message);

    private sealed class RecordingRunner(IProcessRunner inner) : IProcessRunner
    {
        public List<ProcessRequest> Requests { get; } = [];

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            lock (Requests)
                Requests.Add(request);
            return inner.RunAsync(request, cancellationToken);
        }
    }
}
