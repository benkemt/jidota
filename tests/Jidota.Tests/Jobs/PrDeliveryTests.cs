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

// Ticket 24: the draft PR of a job. A job created by the job creation stage (ticket 22) on a bare git origin, a
// real PostgreSQL (Testcontainers), the Project in memory (FakeProject) and the PR hosts in memory.
[Trait("Category", "Integration")]
public sealed class PrDeliveryTests : IClassFixture<PostgresFixture>, IDisposable
{
    private const string SpecUrl = "https://github.com/owner/specs/issues/40";
    private const string T1Url = "https://github.com/owner/specs/issues/41";

    private readonly PostgresFixture _postgres;
    private readonly string _root = Directory.CreateTempSubdirectory("jidota-pr-delivery-").FullName;
    private readonly JidotaPaths _paths;
    private readonly FakeProject _project = new();
    private readonly FakeGitHubPullRequests _gitHub = new();
    private readonly FakeAzureDevOps _azureDevOps = new();
    private readonly List<ProcessRequest> _gitCalls = [];

    public PrDeliveryTests(PostgresFixture postgres)
    {
        _postgres = postgres;
        _paths = new JidotaPaths(Path.Combine(_root, "data"));
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal); // git writes its objects read-only
        Directory.Delete(_root, recursive: true);
    }

    // --- fakes ----------------------------------------------------------------------------------

    private sealed class RecordingRunner(IProcessRunner inner, List<ProcessRequest> requests) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            lock (requests)
                requests.Add(request);
            return inner.RunAsync(request, cancellationToken);
        }
    }

    private sealed class NoSecrets : ISecretMasker
    {
        public string Mask(string text) => text;
    }

    // --- bed ------------------------------------------------------------------------------------

    private sealed record Bed(PullRequestDelivery Delivery, JidotaDatabase Database, StatusWriter Status, Job Job, string Origin, string JobFolder);

    /// <summary>
    /// A job created on an origin at <c>remote/&lt;host path&gt;</c>, with a commit of the builder in its worktree, its
    /// <c>build.md</c>, <c>decision.md</c> and one review round, committed at <paramref name="stage"/>.
    /// </summary>
    private async Task<Bed> NewBedAsync(string hostPath = "github.com/owner/repo.git", JobStage stage = JobStage.Pr, string? reason = null)
    {
        var origin = Path.Combine([_root, "remote", .. hostPath.Split('/')]);
        var codeRepo = origin.Replace('\\', '/');
        var seed = Path.Combine(_root, "seed");
        Git(_root, "init", "--bare", "--initial-branch=main", origin);
        Git(_root, "init", "--initial-branch=main", seed);
        Git(seed, "remote", "add", "origin", codeRepo);
        File.WriteAllText(Path.Combine(seed, "README.md"), "first\n");
        Git(seed, "add", "README.md");
        Git(seed, "-c", "user.email=test@example.com", "-c", "user.name=Test", "commit", "-q", "-m", "first");
        Git(seed, "push", "-q", "origin", "main");

        var body = $"```yaml\nid: T1\nkey: \"#41\"\nparent_spec: {SpecUrl}\ncode_repo: {codeRepo}\nstart_branch: main\ntouches: [src/]\n```\n";
        _project.Add("I_spec", SpecUrl, "The spec", "```yaml\nchild_specs:\n  - T1\n```\n", ProjectStatus.Todo);
        _project.Add("I_t1", T1Url, "T1 — Add the first feature", body, ProjectStatus.Ready);

        var database = new JidotaDatabase(await _postgres.NewDatabaseAsync(), SecretSet.Empty);
        await database.MigrateAsync();
        var runner = new RecordingRunner(new ProcessRunner(NullLogger<ProcessRunner>.Instance), _gitCalls);
        var retry = new CliRetry(runner, NullLogger<CliRetry>.Instance, new CliRetryOptions { BaseDelay = TimeSpan.FromMilliseconds(10) });
        var git = new GitHost(runner, retry, new GitFolders(_paths.DefaultClonesFolder, _paths.WorktreesFolder));
        var status = new StatusWriter(_project, new GitHubProject("owner", 2), database, NullLogger<StatusWriter>.Instance);

        var ticket = Assert.IsType<ParsedIssue.Ticket>(IssueParser.ParseProjectItem("T1 — Add the first feature", body)).Value;
        var job = Assert.IsType<JobCreationOutcome.Created>(await new JobCreation(git, database, status, _paths, NullLogger<JobCreation>.Instance)
            .RunAsync(new JobRequest(ticket, T1Url, body, SpecUrl, "The spec", "The spec body.\n", []))).Job;

        // What the builder, the reviewers and the approver left.
        File.WriteAllText(Path.Combine(job.Worktree, "feature.txt"), "the feature\n");
        Git(job.Worktree, "add", "feature.txt");
        Git(job.Worktree, "-c", "user.email=test@example.com", "-c", "user.name=Test", "commit", "-q", "-m", JobNaming.CommitSubject(job));
        var jobFolder = JobFiles.JobFolder(_paths, job.Id);
        File.WriteAllText(Path.Combine(jobFolder, "build.md"), "STATUS: DONE\n\n# Build\n\n## Proof\n| a | b |\n|---|---|\n| 1 | 2 |\n\n## Test counts\n| | Passed |\n|---|---|\n| After | 3 |\n");
        File.WriteAllText(Path.Combine(jobFolder, "decision.md"), "APPROVE\n\n# Decision\n\n- Proven.\n");
        await database.InTransactionAsync((db, _) =>
        {
            db.ReviewRounds.Add(new ReviewRound { JobId = job.Id, Number = 1, Verdicts = [new() { Reviewer = "security", Verdict = Verdict.Pass }, new() { Reviewer = "code", Verdict = Verdict.Pass }] });
            db.JobWorkItems.Add(new JobWorkItem { JobId = job.Id, Tracker = Tracker.AzureDevOps, ItemId = "1084", Title = "Hide the server version" });
            return Task.CompletedTask;
        });
        await status.TransitionAsync(new JobTransition { JobId = job.Id, To = stage, Reason = reason });
        _gitCalls.Clear();

        var delivery = new PullRequestDelivery(git, _gitHub, _azureDevOps, database, status, _paths, new NoSecrets(), NullLogger<PullRequestDelivery>.Instance);
        return new Bed(delivery, database, status, job, origin, jobFolder);
    }

    private static async Task<Job> JobAsync(Bed bed)
    {
        await using var db = bed.Database.CreateContext();
        return await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == bed.Job.Id);
    }

    private static async Task<List<PullRequestRecord>> PullRequestsAsync(Bed bed)
    {
        await using var db = bed.Database.CreateContext();
        return await db.PullRequests.AsNoTracking().ToListAsync();
    }

    private static Dictionary<string, string> Refs(string origin) =>
        Git(origin, "for-each-ref", "--format=%(refname) %(objectname)").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split(' ')).ToDictionary(p => p[0], p => p[1]);

    // --- tests ----------------------------------------------------------------------------------

    [Fact]
    public async Task Only_the_job_branch_is_pushed_never_with_force_and_a_draft_PR_is_opened()
    {
        var bed = await NewBedAsync();
        var before = Refs(bed.Origin);

        await bed.Delivery.DeliverAsync(bed.Job.Id, escalated: false);

        var after = Refs(bed.Origin);
        Assert.Equal(["refs/heads/factory/" + bed.Job.Id, "refs/heads/main"], after.Keys.Order());
        Assert.Equal(before["refs/heads/main"], after["refs/heads/main"]);
        Assert.Equal(Git(bed.Job.Worktree, "rev-parse", "HEAD"), after["refs/heads/factory/" + bed.Job.Id]);
        var pushes = _gitCalls.Where(c => c.Arguments.Contains("push")).ToList();
        Assert.Equal(["push", "-u", "origin", "factory/" + bed.Job.Id], Assert.Single(pushes).Arguments.SkipWhile(a => a != "push"));
        Assert.All(pushes, p => Assert.DoesNotContain(p.Arguments, a => a.StartsWith("--force") || a == "-f" || a.StartsWith('+')));

        var created = Assert.Single(_gitHub.Created);
        Assert.Equal(("owner/repo", "main", "factory/" + bed.Job.Id, "T1 - Add the first feature (#41)"),
            (created.Repo, created.Base, created.Head, created.Subject));
        Assert.Contains("- Ticket: T1 — " + T1Url, created.Body);
        Assert.Contains("## Features", created.Body);
        Assert.Contains("- ADO 1084 — Hide the server version", created.Body);

        var job = await JobAsync(bed);
        Assert.Equal(JobStage.Pr, job.Stage);
        Assert.Equal(ProjectStatus.InReview, _project.StatusOf(T1Url));
        var pr = Assert.Single(await PullRequestsAsync(bed));
        Assert.Equal((PullRequestHost.GitHub, 17, "https://github.com/owner/repo/pull/17", PullRequestState.Open), (pr.Host, pr.Number, pr.Url, pr.State));
    }

    [Fact]
    public async Task A_second_delivery_updates_the_PR_instead_of_opening_another()
    {
        var bed = await NewBedAsync();
        await bed.Delivery.DeliverAsync(bed.Job.Id, escalated: false);
        // A rework after the PR is open: a new commit, then the job delivered again.
        File.AppendAllText(Path.Combine(bed.Job.Worktree, "feature.txt"), "round 1\n");
        Git(bed.Job.Worktree, "-c", "user.email=test@example.com", "-c", "user.name=Test", "commit", "-q", "-am", "round 1");

        await bed.Delivery.DeliverAsync(bed.Job.Id, escalated: false);

        Assert.Single(_gitHub.Created);
        var updated = Assert.Single(_gitHub.Updated);
        Assert.Equal(("owner/repo", 17, "T1 - Add the first feature (#41)"), (updated.Repo, updated.Number, updated.Subject));
        Assert.Single(await PullRequestsAsync(bed));
        Assert.Equal(Git(bed.Job.Worktree, "rev-parse", "HEAD"), Refs(bed.Origin)["refs/heads/factory/" + bed.Job.Id]);
    }

    [Fact]
    public async Task An_escalated_job_gets_its_PR_with_the_reasons_on_top_and_its_stage_is_left_to_the_loop()
    {
        var bed = await NewBedAsync(reason: "A public contract changed.");

        await bed.Delivery.DeliverAsync(bed.Job.Id, escalated: true);

        Assert.StartsWith("> **Escalated: a human decides.** A public contract changed.", Assert.Single(_gitHub.Created).Body);
        Assert.Single(await PullRequestsAsync(bed));
        // The agent stages send it to needs-human next (ticket 23): delivery leaves the stage as it is.
        Assert.Equal(JobStage.Pr, (await JobAsync(bed)).Stage);
    }

    [Fact]
    public async Task A_job_approved_by_a_human_from_needs_human_goes_to_pr()
    {
        var bed = await NewBedAsync(stage: JobStage.NeedsHuman, reason: "still CHANGES after 2 rework rounds");

        await bed.Delivery.DeliverAsync(bed.Job.Id, escalated: false);

        var job = await JobAsync(bed);
        Assert.Equal((JobStage.Pr, (string?)null), (job.Stage, job.Reason));
        Assert.Equal(ProjectStatus.InReview, _project.StatusOf(T1Url));
    }

    [Fact]
    public async Task A_rejected_push_sends_the_job_to_needs_human_with_draft_PR_failed()
    {
        var bed = await NewBedAsync();
        // The origin refuses every push.
        var hook = Path.Combine(bed.Origin, "hooks", "pre-receive");
        File.WriteAllText(hook, "#!/bin/sh\necho 'push refused by policy' >&2\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        await bed.Delivery.DeliverAsync(bed.Job.Id, escalated: false);

        var job = await JobAsync(bed);
        Assert.Equal(JobStage.NeedsHuman, job.Stage);
        Assert.StartsWith("draft PR failed: ", job.Reason);
        Assert.Contains("push refused by policy", job.Reason);
        Assert.Empty(_gitHub.Created);
        Assert.Empty(await PullRequestsAsync(bed));
        Assert.DoesNotContain("refs/heads/factory/" + bed.Job.Id, Refs(bed.Origin).Keys);
    }

    [Fact]
    public async Task A_worktree_with_uncommitted_changes_is_refused_and_the_job_goes_to_needs_human()
    {
        var bed = await NewBedAsync();
        File.AppendAllText(Path.Combine(bed.Job.Worktree, "feature.txt"), "not committed\n");

        await bed.Delivery.DeliverAsync(bed.Job.Id, escalated: false);

        var job = await JobAsync(bed);
        Assert.Equal(JobStage.NeedsHuman, job.Stage);
        Assert.Equal($"the worktree {bed.Job.Worktree} has uncommitted changes, PR refused", job.Reason);
        Assert.DoesNotContain(_gitCalls, c => c.Arguments.Contains("push"));
        Assert.Empty(_gitHub.Created);
    }

    [Fact]
    public async Task An_Azure_DevOps_host_links_the_scope_work_items_and_gets_the_job_folder_for_the_cut()
    {
        var bed = await NewBedAsync("dev.azure.com/org/proj/_git/repo");

        await bed.Delivery.DeliverAsync(bed.Job.Id, escalated: false);

        var created = Assert.Single(_azureDevOps.Created);
        Assert.Equal(bed.JobFolder, created.JobFolder);
        Assert.DoesNotContain("## Features", created.Body);
        var linked = Assert.Single(_azureDevOps.Linked);
        Assert.Equal(23, linked.Number);
        Assert.Equal([1084], linked.Ids);
        Assert.Empty(_gitHub.Created);
        var pr = Assert.Single(await PullRequestsAsync(bed));
        Assert.Equal((PullRequestHost.AzureDevOps, "https://dev.azure.com/org/proj/_git/repo/pullrequest/23"), (pr.Host, pr.Url));
        Assert.Equal(JobStage.Pr, (await JobAsync(bed)).Stage);
    }

    [Fact]
    public async Task A_failed_work_item_link_sends_the_job_to_needs_human_and_keeps_the_PR()
    {
        var bed = await NewBedAsync("dev.azure.com/org/proj/_git/repo");
        _azureDevOps.FailLink = true;

        await bed.Delivery.DeliverAsync(bed.Job.Id, escalated: false);

        var job = await JobAsync(bed);
        Assert.Equal((JobStage.NeedsHuman, "draft PR failed: TF401019: the work item 1084 does not exist"), (job.Stage, job.Reason));
        Assert.Single(await PullRequestsAsync(bed));
    }

    // --- ticket 25: the job result ----------------------------------------------------------------

    [Fact]
    public async Task After_delivery_the_job_row_holds_the_diff_the_diff_stat_and_the_commits_of_the_branch()
    {
        var bed = await NewBedAsync();
        Assert.Null((await JobAsync(bed)).Diff);

        await bed.Delivery.DeliverAsync(bed.Job.Id, escalated: false);

        var job = await JobAsync(bed);
        Assert.Equal(Git(bed.Job.Worktree, "diff", "origin/main...factory/" + bed.Job.Id) + "\n", job.Diff);
        Assert.Contains("+the feature", job.Diff);
        Assert.Contains("feature.txt | 1 +", job.DiffStat);
        var commit = Assert.Single(job.Commits);
        Assert.Equal((Git(bed.Job.Worktree, "rev-parse", "HEAD"), "T1 - Add the first feature (#41)"), (commit.Sha, commit.Subject));
    }

    [Fact]
    public async Task A_second_delivery_replaces_the_diff_and_the_commits_with_those_of_the_branch_as_it_now_is()
    {
        var bed = await NewBedAsync();
        await bed.Delivery.DeliverAsync(bed.Job.Id, escalated: false);
        File.AppendAllText(Path.Combine(bed.Job.Worktree, "feature.txt"), "round 1\n");
        Git(bed.Job.Worktree, "-c", "user.email=test@example.com", "-c", "user.name=Test", "commit", "-q", "-am", "T1 - Add the first feature (#41) - round 1");

        await bed.Delivery.DeliverAsync(bed.Job.Id, escalated: false);

        var job = await JobAsync(bed);
        Assert.Contains("+round 1", job.Diff);
        Assert.Equal(["T1 - Add the first feature (#41) - round 1", "T1 - Add the first feature (#41)"], job.Commits.Select(c => c.Subject));
    }

    [Fact]
    public async Task A_delivery_whose_push_is_rejected_still_records_the_diff_and_the_commits()
    {
        var bed = await NewBedAsync();
        var hook = Path.Combine(bed.Origin, "hooks", "pre-receive");
        File.WriteAllText(hook, "#!/bin/sh\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        await bed.Delivery.DeliverAsync(bed.Job.Id, escalated: false);

        var job = await JobAsync(bed);
        Assert.Equal(JobStage.NeedsHuman, job.Stage);
        Assert.Contains("+the feature", job.Diff);
        Assert.Single(job.Commits);
        // No PR: absent, not an error.
        Assert.Empty(await PullRequestsAsync(bed));
    }

    [Fact]
    public async Task A_merged_PR_on_the_fake_GitHub_host_stores_its_state_and_merge_commit_with_the_transition_to_done()
    {
        var bed = await NewBedAsync();
        await bed.Delivery.DeliverAsync(bed.Job.Id, escalated: false);
        const string mergeCommit = "4f2a9c1e5b7d3f0a8c6e4b2d0f9a7c5e3b1d9f7a";
        _gitHub.States[("owner/repo", 17)] = new PullRequestStatus(PullRequestState.Merged, mergeCommit);

        // What the poller does for a job at pr (ticket 27): read the state, store it with the transition it calls for.
        var pr = Assert.Single(await PullRequestsAsync(bed));
        var state = await JobResults.ReadPullRequestAsync(pr, bed.Job.CodeRepository, _gitHub, _azureDevOps);
        await bed.Status.TransitionAsync(new JobTransition { JobId = bed.Job.Id, To = JobStage.Done },
            (db, ct) => JobResults.StorePullRequestAsync(db, pr.Url, state, ct));

        pr = Assert.Single(await PullRequestsAsync(bed));
        Assert.Equal((PullRequestState.Merged, mergeCommit), (pr.State, pr.MergeCommit));
        var job = await JobAsync(bed);
        Assert.Equal((JobStage.Done, JobOutcome.Done), (job.Stage, job.Outcome));
        // The merged PR stored with the transition is what lets the Status Done be written (Invariant 1).
        Assert.Equal(ProjectStatus.Done, _project.StatusOf(T1Url));
    }

    [Fact]
    public async Task A_completed_PR_on_the_fake_Azure_DevOps_host_stores_its_last_merge_commit()
    {
        var bed = await NewBedAsync("dev.azure.com/org/proj/_git/repo");
        await bed.Delivery.DeliverAsync(bed.Job.Id, escalated: false);
        _azureDevOps.States[23] = new PullRequestStatus(PullRequestState.Merged, "a1b2c3d4e5f60718293a4b5c6d7e8f9012345678");

        var pr = Assert.Single(await PullRequestsAsync(bed));
        var state = await JobResults.ReadPullRequestAsync(pr, bed.Job.CodeRepository, _gitHub, _azureDevOps);
        await bed.Database.InTransactionAsync((db, ct) => JobResults.StorePullRequestAsync(db, pr.Url, state, ct));

        pr = Assert.Single(await PullRequestsAsync(bed));
        Assert.Equal((PullRequestState.Merged, "a1b2c3d4e5f60718293a4b5c6d7e8f9012345678"), (pr.State, pr.MergeCommit));
    }

    [Fact]
    public async Task A_PR_closed_without_merge_is_stored_closed_with_no_merge_commit()
    {
        var bed = await NewBedAsync();
        await bed.Delivery.DeliverAsync(bed.Job.Id, escalated: false);
        _gitHub.States[("owner/repo", 17)] = new PullRequestStatus(PullRequestState.Closed, null);

        var pr = Assert.Single(await PullRequestsAsync(bed));
        var state = await JobResults.ReadPullRequestAsync(pr, bed.Job.CodeRepository, _gitHub, _azureDevOps);
        await bed.Status.TransitionAsync(new JobTransition { JobId = bed.Job.Id, To = JobStage.NeedsHuman, Reason = "PR closed without merge" },
            (db, ct) => JobResults.StorePullRequestAsync(db, pr.Url, state, ct));

        pr = Assert.Single(await PullRequestsAsync(bed));
        Assert.Equal((PullRequestState.Closed, (string?)null), (pr.State, pr.MergeCommit));
        var job = await JobAsync(bed);
        Assert.Equal((JobOutcome.NeedsHuman, "PR closed without merge"), (job.Outcome, job.Reason));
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
}
