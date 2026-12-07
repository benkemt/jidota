using System.Diagnostics;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Jobs;
using Jidota.Recording;
using Jidota.Spec;
using Jidota.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Tests.Jobs;

// Ticket 22: an eligible ticket turned into a job. Real git on a bare origin named
// <tmp>/remote/github.com/owner/repo.git (a code_repo the git host accepts), a real PostgreSQL
// (Testcontainers) and the Project in memory (FakeProject, ticket 21).
[Trait("Category", "Integration")]
public sealed class JobCreationTests : IClassFixture<PostgresFixture>, IDisposable
{
    private const string SpecUrl = "https://github.com/owner/specs/issues/40";
    private const string T1Url = "https://github.com/owner/specs/issues/41";
    private const string T2Url = "https://github.com/owner/specs/issues/42";

    private readonly PostgresFixture _postgres;
    private readonly string _root = Directory.CreateTempSubdirectory("jidota-job-creation-").FullName;
    private readonly string _seed;
    private readonly string _codeRepo;
    private readonly JidotaPaths _paths;
    private readonly RecordingRunner _runner = new(new ProcessRunner(NullLogger<ProcessRunner>.Instance));
    private readonly GitHost _git;
    private readonly FakeProject _github = new();

    public JobCreationTests(PostgresFixture postgres)
    {
        _postgres = postgres;
        var origin = Path.Combine(_root, "remote", "github.com", "owner", "repo.git");
        _seed = Path.Combine(_root, "seed");
        _codeRepo = origin.Replace('\\', '/');
        _paths = new JidotaPaths(Path.Combine(_root, "data"));
        var retry = new CliRetry(_runner, NullLogger<CliRetry>.Instance, new CliRetryOptions { BaseDelay = TimeSpan.FromMilliseconds(10) });
        _git = new GitHost(_runner, retry, new GitFolders(_paths.DefaultClonesFolder, _paths.WorktreesFolder));

        Git(_root, "init", "--bare", "--initial-branch=main", origin);
        Git(_root, "init", "--initial-branch=main", _seed);
        Git(_seed, "remote", "add", "origin", _codeRepo);
        CommitAndPush("README.md", "first");

        _github.Add("I_spec", SpecUrl, "The spec", "```yaml\nchild_specs:\n  - T1\n```\nThe spec body.\n", ProjectStatus.Todo);
        _github.Add("I_t1", T1Url, "T1 — Add the first feature", TicketBody("T1", _codeRepo, "main"), ProjectStatus.Ready);
        _github.Add("I_t2", T2Url, "T2 — Add the second feature", TicketBody("T2", _codeRepo, "main"), ProjectStatus.Ready);
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal); // git writes its objects read-only
        foreach (var folder in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories))
            new DirectoryInfo(folder).Attributes = FileAttributes.Directory;
        if (!OperatingSystem.IsWindows())
            Process.Start("chmod", ["-R", "u+rwx", _root])!.WaitForExit();
        Directory.Delete(_root, recursive: true);
    }

    private static string TicketBody(string id, string codeRepo, string startBranch) =>
        $"```yaml\nid: {id}\nkey: \"#4{id[1..]}\"\nparent_spec: {SpecUrl}\ncode_repo: {codeRepo}\nbase_commit: abc1234\n" +
        $"start_branch: {startBranch}\ntouches: [src/{id}/]\n```\n\n### What are we building?\nThe {id} body.\n";

    private JobRequest Request(string url, string? codeRepo = null, string startBranch = "main")
    {
        var item = _github.Items.Single(i => i.Content.Url == url);
        var id = item.Content.Title[..2];
        var body = TicketBody(id, codeRepo ?? _codeRepo, startBranch);
        var ticket = Assert.IsType<ParsedIssue.Ticket>(IssueParser.ParseProjectItem(item.Content.Title, body)).Value;
        return new JobRequest(ticket, url, body, SpecUrl, "The spec", "The spec body.\n", []);
    }

    private async Task<(JidotaDatabase Database, JobCreation Creation)> SetUpAsync()
    {
        var database = new JidotaDatabase(await _postgres.NewDatabaseAsync(), SecretSet.Empty);
        await database.MigrateAsync();
        var status = new StatusWriter(_github, new GitHubProject("owner", 2), database, NullLogger<StatusWriter>.Instance);
        return (database, new JobCreation(_git, database, status, _paths, NullLogger<JobCreation>.Instance));
    }

    private static async Task<List<Job>> JobsAsync(JidotaDatabase database)
    {
        await using var db = database.CreateContext();
        return await db.Jobs.AsNoTracking().OrderBy(j => j.Id).ToListAsync();
    }

    private static async Task<List<JobEvent>> EventsAsync(JidotaDatabase database)
    {
        await using var db = database.CreateContext();
        return await db.JobEvents.AsNoTracking().OrderBy(e => e.Id).ToListAsync();
    }

    // Every file and folder of the test root outside <data>/jidota.
    private string[] OutsideJidota() =>
        [.. Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories)
            .Where(p => !p.StartsWith(_paths.Root, StringComparison.OrdinalIgnoreCase))
            // The data folder holds <data>/jidota: created with it, never written in otherwise.
            .Where(p => p != _paths.DataFolder)
            .Order()];

    private string CommitAndPush(string file, string message)
    {
        File.WriteAllText(Path.Combine(_seed, file), message + "\n");
        Git(_seed, "add", file);
        Git(_seed, "-c", "user.email=test@example.com", "-c", "user.name=Test", "commit", "-q", "-m", message);
        Git(_seed, "push", "-q", "origin", "main");
        return Git(_seed, "rev-parse", "HEAD");
    }

    private static string Git(string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)}: {stderr}");
        return stdout.Trim();
    }

    [Fact]
    public async Task Happy_path_job_at_build_worktree_on_its_branch_at_origin_main_spec_md_written_Status_In_Progress()
    {
        var (database, creation) = await SetUpAsync();
        var outside = OutsideJidota();
        var originMain = Git(_seed, "rev-parse", "HEAD");

        var outcome = Assert.IsType<JobCreationOutcome.Created>(await creation.RunAsync(Request(T1Url)));

        var job = Assert.Single(await JobsAsync(database));
        Assert.Equal("001-t1-add-first-feature", job.Id);
        Assert.Equal(job, outcome.Job, (a, b) => a.Id == b.Id && a.Stage == b.Stage);
        Assert.Equal(JobStage.Build, job.Stage);
        Assert.Null(job.PendingStatus);
        Assert.Equal("factory/001-t1-add-first-feature", job.Branch);
        Assert.Equal(Path.Combine(_paths.WorktreesFolder, job.Id), job.Worktree);
        Assert.Equal(["src/T1/"], job.Touches);
        Assert.Equal(("T1", "#41", "Add the first feature", SpecUrl, "The spec", "main"),
            (job.TicketId, job.Key, job.Title, job.SpecUrl, job.SpecTitle, job.StartBranch));

        // The worktree, filled, on factory/<job-id> at origin/main.
        Assert.Equal(job.Branch, Git(job.Worktree, "branch", "--show-current"));
        Assert.Equal(originMain, Git(job.Worktree, "rev-parse", "HEAD"));
        Assert.True(File.Exists(Path.Combine(job.Worktree, "README.md")));
        Assert.Empty(Git(job.Worktree, "status", "--porcelain"));

        // spec.md in the job folder, from the ticket and its spec.
        var spec = await File.ReadAllTextAsync(Path.Combine(_paths.JobsFolder, job.Id, "spec.md"));
        Assert.StartsWith($"# Job {job.Id}\n", spec);
        Assert.Contains("| commit | T1 - Add the first feature (#41) |", spec);
        Assert.Contains("| base_commit | abc1234 |", spec);
        Assert.Contains($"| worktree | {job.Worktree} |", spec);
        Assert.Contains("# T1 — Add the first feature", spec);
        Assert.Contains("The T1 body.", spec);
        Assert.Contains("# The spec\n\nThe spec body.", spec);

        // Status In Progress written, for the ticket and its spec.
        Assert.Equal(ProjectStatus.InProgress, _github.StatusOf(T1Url));
        Assert.Equal(ProjectStatus.InProgress, _github.StatusOf(SpecUrl));
        Assert.Equal([(null, JobStage.Created), (JobStage.Created, JobStage.Build)],
            (await EventsAsync(database)).Select(e => (e.FromStage, (JobStage)e.ToStage!)));

        // Invariant 9: git ran only in the clone and the worktree, and nothing was written outside <data>/jidota.
        Assert.All(_runner.Requests, r => Assert.StartsWith(_paths.Root, r.WorkingDirectory));
        Assert.Equal(outside, OutsideJidota());
    }

    // --- ticket 25: the work items the job implements -----------------------------------------

    private const string SpecWithSources = """
        ```yaml
        child_specs:
          - T1
        sources:
          - ADO #1084 (scope): Hide the server version
          - ADO #1086 (scope): Remove the X-Powered-By header
          - ADO #1090 (context): Security audit 2026
        ```

        The spec body.
        """;

    private static async Task<List<JobWorkItem>> WorkItemsAsync(JidotaDatabase database)
    {
        await using var db = database.CreateContext();
        return await db.JobWorkItems.AsNoTracking().OrderBy(w => w.ItemId).ToListAsync();
    }

    [Fact]
    public async Task A_spec_with_two_ADO_scope_items_and_one_context_item_gives_two_job_work_items_rows()
    {
        var (database, creation) = await SetUpAsync();

        var job = Assert.IsType<JobCreationOutcome.Created>(
            await creation.RunAsync(Request(T1Url) with { SpecBody = SpecWithSources })).Job;

        var items = await WorkItemsAsync(database);
        Assert.Equal(
        [
            (job.Id, Tracker.AzureDevOps, "1084", "Hide the server version"),
            (job.Id, Tracker.AzureDevOps, "1086", "Remove the X-Powered-By header"),
        ], items.Select(w => (w.JobId, w.Tracker, w.ItemId, w.Title)));
        // Only the reference and the title the spec gives: nothing is read from Azure DevOps or GitHub.
        Assert.DoesNotContain(_runner.Requests, r => r.FileName is "az" or "gh");
    }

    [Fact]
    public async Task A_GitHub_issue_scope_item_is_linked_and_a_spec_without_sources_links_none()
    {
        var (database, creation) = await SetUpAsync();
        const string spec = """
            ```yaml
            child_specs:
              - T1
            sources:
              - https://github.com/owner/specs/issues/7 (scope): The feature issue
              - docs/notes.md (scope): a document, not a work item
            ```
            """;

        await creation.RunAsync(Request(T1Url) with { SpecBody = spec });
        await creation.RunAsync(Request(T2Url));

        var item = Assert.Single(await WorkItemsAsync(database));
        Assert.Equal((Tracker.GitHub, "https://github.com/owner/specs/issues/7", "The feature issue"), (item.Tracker, item.ItemId, item.Title));
        Assert.Equal("001-t1-add-first-feature", item.JobId);
    }

    [Fact]
    public async Task The_worktree_starts_at_origin_start_branch_after_a_fetch()
    {
        var (_, creation) = await SetUpAsync();
        await creation.RunAsync(Request(T1Url));
        // A commit lands on origin/main after the clone, and the local main of the clone stays behind.
        var newMain = CommitAndPush("second.txt", "second");
        _runner.Requests.Clear();

        var job = Assert.IsType<JobCreationOutcome.Created>(await creation.RunAsync(Request(T2Url))).Job;

        Assert.Equal(newMain, Git(job.Worktree, "rev-parse", "HEAD"));
        Assert.True(File.Exists(Path.Combine(job.Worktree, "second.txt")));
        var commands = _runner.Requests.Select(r => string.Join(' ', r.Arguments.Skip(2))).ToList();
        var fetch = commands.IndexOf("fetch origin");
        var add = commands.FindIndex(c => c.StartsWith("worktree add"));
        Assert.True(fetch >= 0 && fetch < add, string.Join(" | ", commands));
        Assert.EndsWith(" origin/main", commands[add]);
        Assert.DoesNotContain(commands, c => c.StartsWith("clone"));
    }

    [Fact]
    public async Task Job_event_and_Status_to_write_commit_together_with_no_checkout_under_the_lock()
    {
        var (database, creation) = await SetUpAsync();
        var prepared = Assert.IsType<JobCreationOutcome.Prepared>(await creation.PrepareAsync(Request(T1Url))).Job;

        // A transaction that fails after the step keeps nothing of it.
        await Assert.ThrowsAsync<InvalidOperationException>(() => database.InTransactionAsync(async (db, ct) =>
        {
            await creation.CreateAsync(db, prepared, ct);
            throw new InvalidOperationException("the scheduler failed after the step");
        }));
        Assert.Empty(await JobsAsync(database));
        Assert.Empty(await EventsAsync(database));

        // The step under the scheduler's lock: what git runs there, and what is committed with it.
        _runner.Requests.Clear();
        JobCreationOutcome? created = null;
        await database.InTransactionAsync(async (db, ct) =>
        {
            created = await creation.CreateAsync(db, prepared, ct);
            // Not yet committed: another connection sees no job.
            Assert.Empty(await JobsAsync(database));
        });
        var job = Assert.IsType<JobCreationOutcome.Created>(created).Job;

        var underLock = _runner.Requests.Select(r => r.Arguments.ToList()).ToList();
        var add = Assert.Single(underLock);
        Assert.Equal(["worktree", "add", "--no-checkout", "-b", job.Branch, job.Worktree, "origin/main"], add.Skip(2));
        Assert.DoesNotContain(underLock.SelectMany(a => a), a => a is "reset" or "checkout" or "switch");
        Assert.False(File.Exists(Path.Combine(job.Worktree, "README.md")));

        var stored = Assert.Single(await JobsAsync(database));
        Assert.Equal((JobStage.Created, ProjectStatus.InProgress), (stored.Stage, stored.PendingStatus));
        var created1 = Assert.Single(await EventsAsync(database));
        Assert.Equal((stored.Id, (JobStage?)null, (JobStage?)JobStage.Created, JidotaDatabase.Jidota),
            (created1.JobId, created1.FromStage, created1.ToStage, created1.Who));
        // Nothing written to the Project before the commit.
        Assert.Empty(_github.Writes);

        await creation.AfterCommitAsync(created!);
        Assert.Equal(JobStage.Build, Assert.Single(await JobsAsync(database)).Stage);
        Assert.Equal(ProjectStatus.InProgress, _github.StatusOf(T1Url));
    }

    [Fact]
    public async Task Unknown_host_code_repo_sets_the_ticket_to_Needs_human_and_creates_no_job()
    {
        var (database, creation) = await SetUpAsync();

        var outcome = Assert.IsType<JobCreationOutcome.NeedsHuman>(
            await creation.RunAsync(Request(T1Url, codeRepo: "https://gitlab.com/owner/repo.git")));

        Assert.Equal("unknown host", outcome.Reason);
        Assert.Empty(await JobsAsync(database));
        Assert.Equal(ProjectStatus.NeedsHuman, _github.StatusOf(T1Url));
        Assert.Equal(ProjectStatus.Todo, _github.StatusOf(SpecUrl));
        Assert.Empty(_runner.Requests);
        Assert.False(Directory.Exists(_paths.WorktreesFolder));
    }

    [Fact]
    public async Task A_code_repo_that_cannot_be_cloned_sets_the_ticket_to_Needs_human_with_the_cause_and_no_job_branch()
    {
        var (database, creation) = await SetUpAsync();
        var missing = Path.Combine(_root, "remote", "github.com", "owner", "missing.git").Replace('\\', '/');

        var outcome = Assert.IsType<JobCreationOutcome.NeedsHuman>(await creation.RunAsync(Request(T1Url, codeRepo: missing)));

        Assert.StartsWith($"cannot clone or fetch {missing}: ", outcome.Reason);
        Assert.Contains("missing.git", outcome.Reason[$"cannot clone or fetch {missing}: ".Length..]);
        Assert.Empty(await JobsAsync(database));
        Assert.Equal(ProjectStatus.NeedsHuman, _github.StatusOf(T1Url));
        Assert.DoesNotContain(_runner.Requests, r => r.Arguments.Contains("worktree"));
    }

    [Fact]
    public async Task A_start_branch_missing_on_origin_sets_the_ticket_to_Needs_human_and_creates_no_job()
    {
        var (database, creation) = await SetUpAsync();

        var outcome = Assert.IsType<JobCreationOutcome.NeedsHuman>(await creation.RunAsync(Request(T1Url, startBranch: "develop")));

        Assert.Equal("start_branch develop missing on origin", outcome.Reason);
        Assert.Empty(await JobsAsync(database));
        Assert.Equal(ProjectStatus.NeedsHuman, _github.StatusOf(T1Url));
        Assert.False(Directory.Exists(_paths.WorktreesFolder));
    }

    [Fact]
    public async Task A_worktree_folder_no_job_owns_creates_no_job_is_left_untouched_and_sets_Needs_human_with_its_path()
    {
        var (database, creation) = await SetUpAsync();
        // The folder of the first job id of an empty database, left by someone else.
        var folder = Path.Combine(_paths.WorktreesFolder, "001-t1-add-first-feature");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "mine.txt"), "not jidota's\n");

        var outcome = Assert.IsType<JobCreationOutcome.NeedsHuman>(await creation.RunAsync(Request(T1Url)));

        Assert.Equal($"worktree {folder} already exists", outcome.Reason);
        Assert.Empty(await JobsAsync(database));
        Assert.Equal(["mine.txt"], Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName));
        Assert.Equal("not jidota's\n", await File.ReadAllTextAsync(Path.Combine(folder, "mine.txt")));
        Assert.Equal(ProjectStatus.NeedsHuman, _github.StatusOf(T1Url));
        Assert.DoesNotContain(_runner.Requests, r => r.Arguments.Contains("worktree"));
        Assert.False(Directory.Exists(_paths.JobsFolder));
    }

    [Fact]
    public async Task A_fill_failure_sends_the_job_to_needs_human_with_the_git_message_and_no_run_starts()
    {
        var (database, creation) = await SetUpAsync();
        var prepared = Assert.IsType<JobCreationOutcome.Prepared>(await creation.PrepareAsync(Request(T1Url))).Job;
        JobCreationOutcome? created = null;
        await database.InTransactionAsync(async (db, ct) => created = await creation.CreateAsync(db, prepared, ct));
        var job = Assert.IsType<JobCreationOutcome.Created>(created).Job;
        // The index of the worktree is locked: git reset --hard cannot write it, on any system.
        await File.WriteAllTextAsync(Path.Combine(_git.ClonePath(_codeRepo), ".git", "worktrees", job.Id, "index.lock"), "");

        var ended = Assert.IsType<JobCreationOutcome.Created>(await creation.AfterCommitAsync(created!)).Job;

        AssertFillFailed(await JobsAsync(database), ended, "index.lock");
        await AssertNoRunAsync(database, job);
    }

    [SkippableFact]
    public async Task A_read_only_worktree_folder_sends_the_job_to_needs_human_with_the_git_message_on_Linux()
    {
        Skip.If(OperatingSystem.IsWindows(), "a read-only folder does not stop git on Windows");
        Skip.If(Environment.UserName == "root", "root writes in a read-only folder");
        var (database, creation) = await SetUpAsync();
        var prepared = Assert.IsType<JobCreationOutcome.Prepared>(await creation.PrepareAsync(Request(T1Url))).Job;
        JobCreationOutcome? created = null;
        await database.InTransactionAsync(async (db, ct) => created = await creation.CreateAsync(db, prepared, ct));
        var job = Assert.IsType<JobCreationOutcome.Created>(created).Job;
        Process.Start("chmod", ["0555", job.Worktree])!.WaitForExit();

        var ended = Assert.IsType<JobCreationOutcome.Created>(await creation.AfterCommitAsync(created!)).Job;

        AssertFillFailed(await JobsAsync(database), ended, "Permission denied");
        await AssertNoRunAsync(database, job);
    }

    private void AssertFillFailed(List<Job> jobs, Job ended, string gitMessage)
    {
        var job = Assert.Single(jobs);
        Assert.Equal(JobStage.NeedsHuman, job.Stage);
        Assert.Equal(JobStage.NeedsHuman, ended.Stage);
        Assert.StartsWith("checkout of the worktree failed: ", job.Reason);
        Assert.Contains(gitMessage, job.Reason);
        // The job and its branch exist.
        Assert.Equal(job.Branch, Git(_git.ClonePath(_codeRepo), "branch", "--list", job.Branch).TrimStart('*', '+', ' '));
        Assert.Equal(ProjectStatus.NeedsHuman, _github.StatusOf(T1Url));
        Assert.Null(job.PendingStatus);
    }

    private async Task AssertNoRunAsync(JidotaDatabase database, Job job)
    {
        await using var db = database.CreateContext();
        Assert.Empty(await db.AgentRuns.ToListAsync());
        Assert.False(File.Exists(Path.Combine(_paths.JobsFolder, job.Id, "spec.md")));
    }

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
