using System.Diagnostics;
using System.Text.Json;
using Jidota.Agents;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Jobs;
using Jidota.Recording;
using Jidota.Spec;
using Jidota.Tests.Agents;
using Jidota.Tests.Data;
using Jidota.Tests.Poller;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Tests.Jobs;

// Ticket 23: the build, review, rework and approve stages. A job created by the job creation stage (ticket 22)
// on a bare git origin, a real PostgreSQL (Testcontainers), the Project in memory (FakeProject, ticket 21) and
// FakeClaude (ticket 16) playing each agent from a scenario list, one scenario per call in order.
[Trait("Category", "Integration")]
public sealed class AgentStagesTests : IClassFixture<PostgresFixture>, IDisposable
{
    private const string SpecUrl = "https://github.com/owner/specs/issues/40";
    private const string T1Url = "https://github.com/owner/specs/issues/41";
    private const string Finished = "Fixtures/stream-json/finished.jsonl";

    private readonly PostgresFixture _postgres;
    private readonly string _root = Directory.CreateTempSubdirectory("jidota-agent-stages-").FullName;
    private readonly string _codeRepo;
    private readonly JidotaPaths _paths;
    private readonly FakeProject _github = new();

    public AgentStagesTests(PostgresFixture postgres)
    {
        _postgres = postgres;
        var origin = Path.Combine(_root, "remote", "github.com", "owner", "repo.git");
        var seed = Path.Combine(_root, "seed");
        _codeRepo = origin.Replace('\\', '/');
        _paths = new JidotaPaths(Path.Combine(_root, "data"));

        Git(_root, "init", "--bare", "--initial-branch=main", origin);
        Git(_root, "init", "--initial-branch=main", seed);
        Git(seed, "remote", "add", "origin", _codeRepo);
        File.WriteAllText(Path.Combine(seed, "README.md"), "first\n");
        Git(seed, "add", "README.md");
        Git(seed, "-c", "user.email=test@example.com", "-c", "user.name=Test", "commit", "-q", "-m", "first");
        Git(seed, "push", "-q", "origin", "main");

        _github.Add("I_spec", SpecUrl, "The spec", "```yaml\nchild_specs:\n  - T1\n```\nThe spec body.\n", ProjectStatus.Todo);
        _github.Add("I_t1", T1Url, "T1 — Add the first feature", TicketBody(), ProjectStatus.Ready);
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal); // git writes its objects read-only
        Directory.Delete(_root, recursive: true);
    }

    private string TicketBody() =>
        $"```yaml\nid: T1\nkey: \"#41\"\nparent_spec: {SpecUrl}\ncode_repo: {_codeRepo}\nstart_branch: main\ntouches: [src/]\n```\n\n" +
        "### What are we building?\nThe T1 body.\n";

    // --- scenarios ------------------------------------------------------------------------------

    private static object Agent(string file, string content, bool commit = false, int lineDelayMs = 0) => new
    {
        stdout = Finished,
        lineDelayMs,
        writeFiles = new[] { new { path = file, content } },
        commit,
        exitCode = 0,
    };

    private static object Builder(string firstLine = "STATUS: DONE", string rest = "\n# Build\n") =>
        Agent("{jobFolder}/build.md", firstLine + "\n" + rest, commit: true);

    // Reviewers start together: which of the two takes which scenario is not known, but each scenario writes
    // its own reviewer's file, so the round gets both files whichever way round they ran.
    private static object Review(string reviewer, string verdict, int lineDelayMs = 0) =>
        Agent("{roundFolder}/review-" + reviewer + ".md", $"VERDICT: {verdict}\n\n# Review\n", lineDelayMs: lineDelayMs);

    private static object Approver(string decision, string reasons = "- Every Done when line has its proof.\n") =>
        Agent("{jobFolder}/decision.md", decision + "\n\n" + reasons);

    private static readonly object Hang = new { hang = true };

    // --- bed ------------------------------------------------------------------------------------

    private sealed record Bed(AgentStages Stages, JidotaDatabase Database, Job Job, Watcher Watcher, FakePause Pause, FakeDelivery Delivery,
        StatusWriter Status, GitHost Git);

    // Records the reports; with no controller, never holds a run (a paused run starts again at once), else hands both
    // calls to the real one (ticket 28).
    private sealed class FakePause(PauseController? inner) : IPauseController
    {
        public List<(string JobId, AgentRunOutcome Run)> Reports { get; } = [];

        public Task ReportAsync(string jobId, AgentRunOutcome run, CancellationToken cancellationToken = default)
        {
            lock (Reports)
                Reports.Add((jobId, run));
            return inner?.ReportAsync(jobId, run, cancellationToken) ?? Task.CompletedTask;
        }

        public Task WaitUntilRunsAllowedAsync(CancellationToken cancellationToken = default) =>
            inner?.WaitUntilRunsAllowedAsync(cancellationToken) ?? Task.CompletedTask;
    }

    // Ticket 24 delivers; here the call is recorded with the stage the job is committed at.
    private sealed class FakeDelivery(Func<JidotaDatabase> database) : IPullRequestStage
    {
        public List<(string JobId, bool Escalated, JobStage StageAtCall)> Calls { get; } = [];

        public async Task DeliverAsync(string jobId, bool escalated, CancellationToken cancellationToken = default)
        {
            await using var db = database().CreateContext();
            var stage = (await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == jobId, cancellationToken)).Stage;
            Calls.Add((jobId, escalated, stage));
        }
    }

    /// <summary>One <c>claude</c> process: its agent, when it started and ended, and the job as committed when it started.</summary>
    private sealed record Started(string Agent, string[] Args, DateTimeOffset Start, DateTimeOffset End, JobStage StageAtStart, int Round, int EventsAtStart);

    // Reads the job in the database at the moment the launcher asks for a process, then starts it.
    private sealed class Watcher(IProcessRunner inner) : IProcessRunner
    {
        public JidotaDatabase? Database { get; set; }

        public List<Started> Runs { get; } = [];

        public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            if (request.FileName != FakeClaudeTests.Executable)
                return await inner.RunAsync(request, cancellationToken);

            Job job;
            int events;
            await using (var db = Database!.CreateContext())
            {
                job = await db.Jobs.AsNoTracking().SingleAsync(CancellationToken.None);
                events = await db.JobEvents.CountAsync(CancellationToken.None);
            }
            var start = DateTimeOffset.UtcNow;
            try
            {
                return await inner.RunAsync(request, cancellationToken);
            }
            finally
            {
                var args = request.Arguments.ToArray();
                var system = args[Array.IndexOf(args, "--append-system-prompt-file") + 1];
                var agent = Path.GetFileNameWithoutExtension(system)["system-".Length..];
                lock (Runs)
                    Runs.Add(new Started(agent, args, start, DateTimeOffset.UtcNow, job.Stage, job.Round, events));
            }
        }
    }

    /// <param name="specBody">The body of the job's spec; its <c>(scope)</c> sources are the job's work items.</param>
    /// <param name="delivery">The pr stage; <c>null</c>: <see cref="FakeDelivery"/>, which records the call only.</param>
    /// <param name="pause">The real pause controller (ticket 28), also given every rate-limit event by the launcher;
    /// <c>null</c>: a pause that never holds a run.</param>
    private async Task<Bed> NewBedAsync(object[] scenarios, TimeSpan? runDuration = null, string specBody = "The spec body.\n",
        Func<GitHost, JidotaDatabase, StatusWriter, IPullRequestStage>? delivery = null, PauseController? pause = null)
    {
        var database = new JidotaDatabase(await _postgres.NewDatabaseAsync(), SecretSet.Empty);
        await database.MigrateAsync();
        var config = new JidotaConfig
        {
            Project = "owner/2", IssuesRepository = "owner/specs",
            Postgres = new PostgresConnection { Host = "127.0.0.1", Port = 5433, Database = "jidota", User = "jidota" },
            ClonesFolder = _paths.DefaultClonesFolder,
        };

        var watcher = new Watcher(new ProcessRunner(NullLogger<ProcessRunner>.Instance)) { Database = database };
        var retry = new CliRetry(watcher, NullLogger<CliRetry>.Instance, new CliRetryOptions { BaseDelay = TimeSpan.FromMilliseconds(10) });
        var git = new GitHost(watcher, retry, new GitFolders(_paths.DefaultClonesFolder, _paths.WorktreesFolder));
        var status = new StatusWriter(_github, new GitHubProject("owner", 2), database, NullLogger<StatusWriter>.Instance);

        // The job, at build, as the job creation stage leaves it.
        var item = _github.Items.Single(i => i.Content.Url == T1Url);
        var ticket = Assert.IsType<ParsedIssue.Ticket>(IssueParser.ParseProjectItem(item.Content.Title, TicketBody())).Value;
        var creation = new JobCreation(git, database, status, _paths, NullLogger<JobCreation>.Instance);
        var created = Assert.IsType<JobCreationOutcome.Created>(
            await creation.RunAsync(new JobRequest(ticket, T1Url, TicketBody(), SpecUrl, "The spec", specBody, [])));
        Assert.Equal(JobStage.Build, created.Job.Stage);

        var scenario = Path.Combine(_root, "scenario.json");
        File.WriteAllText(scenario, JsonSerializer.Serialize(scenarios));
        var launcher = new AgentLauncher(_paths, config, database, new NoSecrets(), git, watcher, new AgentLauncherOptions
        {
            ClaudeExecutable = FakeClaudeTests.Executable,
            RunDuration = runDuration ?? TimeSpan.FromSeconds(60),
            // No Claude account and no network, as in the FakeClaude tests.
            Environment = new Dictionary<string, string?>
            {
                ["FAKE_CLAUDE_SCENARIO"] = scenario,
                ["CLAUDE_CODE_OAUTH_TOKEN"] = null,
                ["ANTHROPIC_API_KEY"] = null,
                ["HTTP_PROXY"] = "http://127.0.0.1:9",
                ["HTTPS_PROXY"] = "http://127.0.0.1:9",
            },
        }, NullLogger<AgentLauncher>.Instance, rateLimits: pause);

        var fakePause = new FakePause(pause);
        var fakeDelivery = new FakeDelivery(() => database);
        var stages = new AgentStages(launcher, database, status, config, _paths, fakePause, delivery?.Invoke(git, database, status) ?? fakeDelivery,
            NullLogger<AgentStages>.Instance);
        return new Bed(stages, database, created.Job, watcher, fakePause, fakeDelivery, status, git);
    }

    private sealed class NoSecrets : IRefreshingSecretMasker
    {
        public string Mask(string text) => text;

        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private static async Task<List<AgentRun>> RunsAsync(Bed bed)
    {
        await using var db = bed.Database.CreateContext();
        return await db.AgentRuns.AsNoTracking().OrderBy(r => r.Id).ToListAsync();
    }

    private static async Task<List<(JobStage? From, JobStage To, string? Note)>> TransitionsAsync(Bed bed)
    {
        await using var db = bed.Database.CreateContext();
        return [.. (await db.JobEvents.AsNoTracking().OrderBy(e => e.Id).ToListAsync()).Select(e => (e.FromStage, (JobStage)e.ToStage!, e.Note))];
    }

    private static async Task<List<ReviewRound>> RoundsAsync(Bed bed)
    {
        await using var db = bed.Database.CreateContext();
        return await db.ReviewRounds.AsNoTracking().OrderBy(r => r.Number).ToListAsync();
    }

    private static JobStage[] Stages(IEnumerable<(JobStage? From, JobStage To, string? Note)> events) => [.. events.Select(e => e.To)];

    private static string Value(string[] args, string flag) => args[Array.IndexOf(args, flag) + 1];

    // --- tests ----------------------------------------------------------------------------------

    [Fact]
    public async Task Happy_path_build_DONE_both_reviewers_PASS_APPROVE_reaches_pr_with_4_runs()
    {
        var bed = await NewBedAsync([Builder(), Review("security", "PASS"), Review("code", "PASS"), Approver("APPROVE")]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal(StagesStop.Pr, result.Stop);
        Assert.Equal(JobStage.Pr, result.Job.Stage);
        Assert.Null(result.Job.Reason);
        Assert.Equal(1, result.Job.Round);
        Assert.Equal(ProjectStatus.InReview, _github.StatusOf(T1Url));
        Assert.Null(result.Job.PendingStatus);

        var runs = await RunsAsync(bed);
        Assert.Equal(4, runs.Count);
        Assert.Equal(["builder", "approver"], new[] { runs[0].Agent, runs[3].Agent });
        Assert.Equal(["code-reviewer", "security-reviewer"], runs.Skip(1).Take(2).Select(r => r.Agent).Order());
        Assert.Equal([0, 1, 1, 1], runs.Select(r => r.Round));
        Assert.All(runs, r => Assert.Equal((RunEndStatus.Finished, 1), (r.EndStatus, r.Attempt)));

        Assert.Equal([JobStage.Created, JobStage.Build, JobStage.Review, JobStage.Approve, JobStage.Pr], Stages(await TransitionsAsync(bed)));
        var round = Assert.Single(await RoundsAsync(bed));
        Assert.Equal(1, round.Number);
        Assert.All(round.Verdicts, v => Assert.Equal(Verdict.Pass, v.Verdict));
        Assert.Equal([(bed.Job.Id, false, JobStage.Pr)], bed.Delivery.Calls);
        // The builder session is stored for a rework.
        Assert.Equal(Guid.Parse(Value(bed.Watcher.Runs.Single(r => r.Agent == "builder").Args, "--session-id")), result.Job.BuilderSessionId);
    }

    [Fact]
    public async Task A_transition_is_committed_before_the_next_run_starts()
    {
        var bed = await NewBedAsync([Builder(), Review("security", "CHANGES"), Review("code", "PASS"), Builder(),
            Review("security", "PASS"), Review("code", "PASS"), Approver("APPROVE")]);

        await bed.Stages.RunAsync(bed.Job.Id);

        // Each run started with its own stage and round committed, the Status of that stage written.
        var seen = bed.Watcher.Runs.OrderBy(r => r.Start).Select(r => (Agent: r.Agent.EndsWith("-reviewer") ? "reviewer" : r.Agent, r.StageAtStart, r.Round)).ToList();
        Assert.Equal(
        [
            ("builder", JobStage.Build, 0),
            ("reviewer", JobStage.Review, 1), ("reviewer", JobStage.Review, 1),
            ("builder", JobStage.Rework, 1),
            ("reviewer", JobStage.Review, 2), ("reviewer", JobStage.Review, 2),
            ("approver", JobStage.Approve, 2),
        ], seen);
    }

    [Fact]
    public async Task Review_CHANGES_once_reworks_with_resume_of_the_builder_session_then_PASS_then_approve()
    {
        var bed = await NewBedAsync([Builder(), Review("security", "CHANGES"), Review("code", "PASS"), Builder(),
            Review("security", "PASS"), Review("code", "PASS"), Approver("APPROVE")]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal(JobStage.Pr, result.Job.Stage);
        Assert.Equal(2, result.Job.Round);
        var builders = bed.Watcher.Runs.Where(r => r.Agent == "builder").OrderBy(r => r.Start).ToList();
        Assert.Equal(2, builders.Count);
        var session = Value(builders[0].Args, "--session-id");
        // The rework resumes the build's session, in mode rework with the round folder.
        Assert.Equal(session, Value(builders[1].Args, "--resume"));
        Assert.DoesNotContain("--session-id", builders[1].Args);
        var jobFolder = JobFiles.JobFolder(_paths, bed.Job.Id);
        Assert.Equal($"Mode: rework. Job folder: {jobFolder}. Round folder: {JobFiles.RoundFolder(jobFolder, 1)}. Worktree: {Path.GetFullPath(bed.Job.Worktree)}",
            Value(builders[1].Args, "-p"));
        Assert.Equal(Guid.Parse(session), result.Job.BuilderSessionId);

        Assert.Equal([JobStage.Created, JobStage.Build, JobStage.Review, JobStage.Rework, JobStage.Review, JobStage.Approve, JobStage.Pr],
            Stages(await TransitionsAsync(bed)));
        var rounds = await RoundsAsync(bed);
        Assert.Equal([1, 2], rounds.Select(r => r.Number));
        Assert.Contains(rounds[0].Verdicts, v => v.Verdict == Verdict.Changes);
        Assert.All(rounds[1].Verdicts, v => Assert.Equal(Verdict.Pass, v.Verdict));
        Assert.Equal(7, (await RunsAsync(bed)).Count);
    }

    [Fact]
    public async Task A_rework_whose_resume_fails_starts_a_fresh_builder_and_stores_its_new_session_id()
    {
        // The rework's --resume: FakeClaude exits with an error and no output, as claude does for a session it cannot resume.
        var bed = await NewBedAsync([Builder(), Review("security", "CHANGES"), Review("code", "PASS"), new { exitCode = 1 }, Builder(),
            Review("security", "PASS"), Review("code", "PASS"), Approver("APPROVE")]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal(JobStage.Pr, result.Job.Stage);
        var builders = bed.Watcher.Runs.Where(r => r.Agent == "builder").OrderBy(r => r.Start).ToList();
        Assert.Equal(3, builders.Count);
        var first = Value(builders[0].Args, "--session-id");
        Assert.Equal(first, Value(builders[1].Args, "--resume"));
        // The fresh builder: same task, a new session chosen by jidota, stored on the job.
        var fresh = Value(builders[2].Args, "--session-id");
        Assert.DoesNotContain("--resume", builders[2].Args);
        Assert.NotEqual(first, fresh);
        Assert.Equal(Value(builders[1].Args, "-p"), Value(builders[2].Args, "-p"));
        Assert.Equal(Guid.Parse(fresh), result.Job.BuilderSessionId);

        var reworks = (await RunsAsync(bed)).Where(r => r.Agent == "builder" && r.Round == 1).ToList();
        Assert.Equal([(RunEndStatus.Crashed, 1), (RunEndStatus.Finished, 2)], reworks.Select(r => (r.EndStatus, r.Attempt)));
    }

    [Fact]
    public async Task BLOCKED_goes_to_blocked_with_pass_and_reason()
    {
        var bed = await NewBedAsync([Builder("STATUS: BLOCKED", "\n# Build\n\n## Blocked\n\n- Pass: 2 — Plan\n- Reason: the ticket names no port\n")]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal(StagesStop.Blocked, result.Stop);
        Assert.Equal(JobStage.Blocked, result.Job.Stage);
        Assert.Equal("2 — Plan: the ticket names no port", result.Job.Reason);
        Assert.Equal(ProjectStatus.NeedsHuman, _github.StatusOf(T1Url));
        Assert.Single(await RunsAsync(bed));
        Assert.Empty(bed.Delivery.Calls);
    }

    [Fact]
    public async Task ESCALATE_goes_to_pr_with_the_reasons_then_needs_human()
    {
        var bed = await NewBedAsync([Builder(), Review("security", "PASS"), Review("code", "PASS"),
            Approver("ESCALATE", "- A public contract changed: src/Api.cs (build.md, Proof).\n- Diff: 2 files, +10 / -1, all in touches\n")]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal(StagesStop.NeedsHuman, result.Stop);
        Assert.Equal(JobStage.NeedsHuman, result.Job.Stage);
        const string reason = "A public contract changed: src/Api.cs (build.md, Proof).";
        Assert.Equal(reason, result.Job.Reason);
        // Delivered at pr, escalated: the PR has the reasons on top (ticket 24).
        Assert.Equal([(bed.Job.Id, true, JobStage.Pr)], bed.Delivery.Calls);
        Assert.Equal([JobStage.Created, JobStage.Build, JobStage.Review, JobStage.Approve, JobStage.Pr, JobStage.NeedsHuman],
            Stages(await TransitionsAsync(bed)));
        Assert.Equal(ProjectStatus.NeedsHuman, _github.StatusOf(T1Url));
    }

    [Fact]
    public async Task A_hanging_builder_past_the_run_duration_is_restarted_once_then_needs_human()
    {
        var bed = await NewBedAsync([Hang, Hang], runDuration: TimeSpan.FromSeconds(2));

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal(StagesStop.NeedsHuman, result.Stop);
        Assert.Equal(JobStage.NeedsHuman, result.Job.Stage);
        Assert.Equal("builder: run ended timeout after one restart", result.Job.Reason);
        var runs = await RunsAsync(bed);
        // Each restart is a new row, attempt + 1.
        Assert.Equal([(RunEndStatus.Timeout, 1), (RunEndStatus.Timeout, 2)], runs.Select(r => (r.EndStatus, r.Attempt)));
        Assert.Equal([JobStage.Created, JobStage.Build, JobStage.NeedsHuman], Stages(await TransitionsAsync(bed)));
    }

    [Fact]
    public async Task A_denied_permission_sends_the_job_to_needs_human_with_the_tool_and_its_input()
    {
        var bed = await NewBedAsync([new { stdout = "Fixtures/stream-json/permission-denied.jsonl", exitCode = 0 }]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal(StagesStop.NeedsHuman, result.Stop);
        Assert.Equal(JobStage.NeedsHuman, result.Job.Stage);
        Assert.StartsWith("builder: permission denied: Bash ", result.Job.Reason);
        Assert.Contains("git tag spike-check", result.Job.Reason);
        Assert.Equal([RunEndStatus.PermissionDenied], (await RunsAsync(bed)).Select(r => r.EndStatus));
    }

    private const string Denied = "Fixtures/stream-json/permission-denied.jsonl";

    private static object DeniedAgent(string file, string content) =>
        new { stdout = Denied, writeFiles = new[] { new { path = file, content } }, commit = false, exitCode = 0 };

    [Fact]
    public async Task A_builder_done_despite_a_denied_permission_goes_on_to_review()
    {
        var bed = await NewBedAsync([DeniedAgent("{jobFolder}/build.md", "STATUS: DONE\n\n# Build\n"),
            Review("security", "PASS"), Review("code", "PASS"), Approver("APPROVE")]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal(StagesStop.Pr, result.Stop);
        // The denial stays visible on the run.
        Assert.Equal(RunEndStatus.PermissionDenied, (await RunsAsync(bed)).Single(r => r.Agent == "builder").EndStatus);
    }

    [Fact]
    public async Task A_builder_blocked_with_a_denied_permission_goes_to_needs_human()
    {
        var bed = await NewBedAsync([DeniedAgent("{jobFolder}/build.md", "STATUS: BLOCKED\n\n- Reason: denied\n")]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal(StagesStop.NeedsHuman, result.Stop);
        Assert.StartsWith("builder: permission denied: Bash ", result.Job.Reason);
    }

    [Fact]
    public async Task A_denied_rework_does_not_go_on_with_the_status_of_an_earlier_round()
    {
        // The build leaves STATUS: DONE; the denied rework writes nothing.
        var bed = await NewBedAsync([Builder(), Review("security", "CHANGES"), Review("code", "PASS"), new { stdout = Denied, exitCode = 0 }]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal(StagesStop.NeedsHuman, result.Stop);
        Assert.StartsWith("builder: permission denied: Bash ", result.Job.Reason);
    }

    [Fact]
    public async Task A_reviewer_denied_a_permission_sends_the_job_to_needs_human_whatever_its_verdict()
    {
        var bed = await NewBedAsync([Builder(), DeniedAgent("{roundFolder}/review-security.md", "VERDICT: PASS\n"),
            DeniedAgent("{roundFolder}/review-code.md", "VERDICT: PASS\n")]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal(StagesStop.NeedsHuman, result.Stop);
        Assert.Contains("-reviewer: permission denied: Bash ", result.Job.Reason);
    }

    [Fact]
    public async Task The_two_reviewers_start_together_and_the_approver_starts_after_both()
    {
        // Each reviewer lasts a while, so that one started after the other had ended would be seen.
        var bed = await NewBedAsync([Builder(), Review("security", "PASS", lineDelayMs: 100), Review("code", "PASS", lineDelayMs: 100), Approver("APPROVE")]);

        await bed.Stages.RunAsync(bed.Job.Id);

        var reviewers = bed.Watcher.Runs.Where(r => r.Agent.EndsWith("-reviewer")).ToList();
        Assert.Equal(["code-reviewer", "security-reviewer"], reviewers.Select(r => r.Agent).Order());
        Assert.True((reviewers.Max(r => r.Start) - reviewers.Min(r => r.Start)).Duration() < TimeSpan.FromSeconds(1),
            "both reviewers start within the same second");
        Assert.True(reviewers[0].Start < reviewers[1].End && reviewers[1].Start < reviewers[0].End, "the reviewers run at the same time");
        var approver = bed.Watcher.Runs.Single(r => r.Agent == "approver");
        Assert.All(reviewers, r => Assert.True(approver.Start >= r.End, "the approver starts once both reviewers have ended"));
        var builder = bed.Watcher.Runs.Single(r => r.Agent == "builder");
        Assert.All(reviewers, r => Assert.True(r.Start >= builder.End));
    }

    [Fact]
    public async Task A_reviewer_that_writes_no_file_is_sent_back_once_then_the_job_goes_to_needs_human()
    {
        // The security reviewer's scenario writes nothing, twice; the code reviewer passes.
        var silent = new { stdout = Finished, exitCode = 0 };
        var bed = await NewBedAsync([Builder(), silent, Review("code", "PASS"), silent]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        // Which reviewer took the silent scenario is not known: the one whose file is missing was sent back.
        Assert.Equal(StagesStop.NeedsHuman, result.Stop);
        Assert.Matches(@"^(security|code)-reviewer: missing round-1/review-(security|code)\.md$", result.Job.Reason);
        var runs = await RunsAsync(bed);
        var resent = runs.Where(r => r.Round == 1).GroupBy(r => r.Agent).Single(g => g.Count() == 2);
        Assert.Equal([1, 2], resent.Select(r => r.Attempt));
    }

    /// <summary>A run that writes no file: the lines of a finished run, with a rate-limit event before its result.</summary>
    private object RateLimited(string info) => new { stdout = RateLimitedLines(info), exitCode = 0 };

    /// <summary>The lines of <c>finished.jsonl</c> with <c>rate_limit_info</c> <paramref name="info"/> before its result.</summary>
    private string RateLimitedLines(string info)
    {
        var path = Path.Combine(_root, $"rate-limited-{Guid.NewGuid():N}.jsonl");
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "stream-json", "finished.jsonl")).ToList();
        lines.Insert(lines.Count - 1, """{"type":"rate_limit_event","rate_limit_info":{""" + info + "}}");
        File.WriteAllLines(path, lines);
        return path;
    }

    private static string Rejected(DateTimeOffset? resetsAt) =>
        "\"status\":\"rejected\"" + (resetsAt is { } at ? $",\"resetsAt\":{at.ToUnixTimeSeconds()}" : "");

    [Fact]
    public async Task A_quota_run_is_reported_to_the_pause_and_started_again_without_counting_as_a_failure()
    {
        // Quota, then a crash: the crash still has its one restart, so the quota run used none.
        var bed = await NewBedAsync([RateLimited(Rejected(DateTimeOffset.FromUnixTimeSeconds(1900000000))), new { exitCode = 1 }, Builder(),
            Review("security", "PASS"), Review("code", "PASS"), Approver("APPROVE")]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal((StagesStop.Pr, JobStage.Pr), (result.Stop, result.Job.Stage));
        var report = Assert.Single(bed.Pause.Reports);
        Assert.Equal((bed.Job.Id, RunEndStatus.Quota), (report.JobId, report.Run.EndStatus));
        Assert.Equal([(RunEndStatus.Quota, 1), (RunEndStatus.Crashed, 2), (RunEndStatus.Finished, 3)],
            (await RunsAsync(bed)).Where(r => r.Agent == "builder").Select(r => (r.EndStatus, r.Attempt)));
        Assert.DoesNotContain(JobStage.NeedsHuman, Stages(await TransitionsAsync(bed)));
    }

    [Fact]
    public async Task A_budget_run_is_restarted_once_then_needs_human()
    {
        var budget = new { stdout = "Fixtures/stream-json/budget.jsonl", exitCode = 1 };
        var bed = await NewBedAsync([budget, budget]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal("builder: run ended budget after one restart", result.Job.Reason);
        Assert.Equal([(RunEndStatus.Budget, 1), (RunEndStatus.Budget, 2)], (await RunsAsync(bed)).Select(r => (r.EndStatus, r.Attempt)));
    }

    [Fact]
    public async Task A_crashed_run_is_restarted_once_and_a_restart_that_finishes_carries_on()
    {
        var bed = await NewBedAsync([new { exitCode = 1 }, Builder(), Review("security", "PASS"), Review("code", "PASS"), Approver("APPROVE")]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal(JobStage.Pr, result.Job.Stage);
        Assert.Equal([(RunEndStatus.Crashed, 1), (RunEndStatus.Finished, 2)],
            (await RunsAsync(bed)).Where(r => r.Agent == "builder").Select(r => (r.EndStatus, r.Attempt)));
    }

    [Fact]
    public async Task A_second_crash_sends_the_job_to_needs_human()
    {
        var bed = await NewBedAsync([new { exitCode = 1 }, new { exitCode = 1 }]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal("builder: run ended crashed after one restart", result.Job.Reason);
        Assert.Equal(JobStage.NeedsHuman, result.Job.Stage);
    }

    [Fact]
    public async Task An_auth_run_is_reported_to_the_pause_and_started_again_after_it()
    {
        var bed = await NewBedAsync([new { stdout = "Fixtures/stream-json/auth.jsonl", exitCode = 1 }, Builder(),
            Review("security", "PASS"), Review("code", "PASS"), Approver("APPROVE")]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal(JobStage.Pr, result.Job.Stage);
        Assert.Equal(RunEndStatus.Auth, Assert.Single(bed.Pause.Reports).Run.EndStatus);
        Assert.Equal([(RunEndStatus.Auth, 1), (RunEndStatus.Finished, 2)],
            (await RunsAsync(bed)).Where(r => r.Agent == "builder").Select(r => (r.EndStatus, r.Attempt)));
    }

    // --- ticket 28: the global pause, with the real controller and a clock moved by hand --------------

    private static PauseController NewPause(ManualClock clock, double? threshold = null) => new(new JidotaConfig
    {
        Project = "owner/2", IssuesRepository = "owner/specs",
        Postgres = new PostgresConnection { Host = "127.0.0.1", Port = 5433, Database = "jidota", User = "jidota" },
        QuotaWarningThreshold = threshold,
    }, NullLogger<PauseController>.Instance, clock);

    /// <summary>Waits, in real time, for what a run in the background brings about.</summary>
    private static async Task UntilAsync(Func<Task<bool>> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(60))
                throw new TimeoutException($"Still not {what} after 60 s.");
            await Task.Delay(50);
        }
    }

    private static async Task<JobStage> StageAsync(Bed bed)
    {
        await using var db = bed.Database.CreateContext();
        return (await db.Jobs.AsNoTracking().SingleAsync()).Stage;
    }

    [Fact]
    public async Task Pause_on_quota_keeps_the_job_at_its_stage_and_starts_the_cut_run_again_at_resetsAt()
    {
        var clock = new ManualClock();
        using var pause = NewPause(clock);
        var bed = await NewBedAsync([RateLimited(Rejected(clock.GetUtcNow() + TimeSpan.FromMinutes(10))), Builder(),
            Review("security", "PASS"), Review("code", "PASS"), Approver("APPROVE")], pause: pause);

        var running = bed.Stages.RunAsync(bed.Job.Id);
        await UntilAsync(() => Task.FromResult(pause.State.Paused == PauseReason.Quota), "paused");
        Assert.Equal(clock.GetUtcNow() + TimeSpan.FromMinutes(10), pause.State.ResumesAt);

        clock.Advance(TimeSpan.FromMinutes(9));
        await Task.Delay(500);
        Assert.Equal(PauseReason.Quota, pause.State.Paused);
        Assert.Single(bed.Watcher.Runs);
        Assert.Equal(JobStage.Build, await StageAsync(bed));
        Assert.False(running.IsCompleted);

        clock.Advance(TimeSpan.FromMinutes(1));
        var result = await running.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal("running", pause.State.Text);
        Assert.Equal(JobStage.Pr, result.Job.Stage);
        Assert.Equal([(RunEndStatus.Quota, 1), (RunEndStatus.Finished, 2)],
            (await RunsAsync(bed)).Where(r => r.Agent == "builder").Select(r => (r.EndStatus, r.Attempt)));
        Assert.DoesNotContain(JobStage.NeedsHuman, Stages(await TransitionsAsync(bed)));
    }

    [Fact]
    public async Task Pause_on_auth_lasts_until_resume_and_the_clock_alone_never_ends_it()
    {
        var clock = new ManualClock();
        using var pause = NewPause(clock);
        var bed = await NewBedAsync([new { stdout = "Fixtures/stream-json/auth.jsonl", exitCode = 1 }, Builder(),
            Review("security", "PASS"), Review("code", "PASS"), Approver("APPROVE")], pause: pause);

        var running = bed.Stages.RunAsync(bed.Job.Id);
        await UntilAsync(() => Task.FromResult(pause.State.Paused == PauseReason.Auth), "paused");

        clock.Advance(TimeSpan.FromDays(7));
        await Task.Delay(500);
        Assert.Equal(PauseReason.Auth, pause.State.Paused);
        Assert.Single(bed.Watcher.Runs);
        Assert.Equal(JobStage.Build, await StageAsync(bed));

        Assert.True(pause.Resume());
        var result = await running.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(JobStage.Pr, result.Job.Stage);
        Assert.DoesNotContain(JobStage.NeedsHuman, Stages(await TransitionsAsync(bed)));
    }

    [Fact]
    public async Task Pause_on_quota_does_not_stop_a_run_in_progress()
    {
        var clock = new ManualClock();
        using var pause = NewPause(clock);
        // One reviewer is rejected at once, the other is slow and finishes during the pause. Which reviewer takes which
        // scenario is not known, so the run after the pause writes both files (the one already written is unchanged).
        var both = new
        {
            stdout = Finished,
            writeFiles = new[]
            {
                new { path = "{roundFolder}/review-security.md", content = "VERDICT: PASS\n\n# Review\n" },
                new { path = "{roundFolder}/review-code.md", content = "VERDICT: PASS\n\n# Review\n" },
            },
            exitCode = 0,
        };
        var bed = await NewBedAsync([Builder(), RateLimited(Rejected(null)), Review("security", "PASS", lineDelayMs: 150), both,
            Approver("APPROVE")], pause: pause);

        var running = bed.Stages.RunAsync(bed.Job.Id);
        await UntilAsync(() => Task.FromResult(pause.State.Paused == PauseReason.Quota), "paused");
        Assert.Equal(clock.GetUtcNow() + PauseController.QuotaRetry, pause.State.ResumesAt);
        // The slow reviewer goes on and finishes while runs are paused.
        await UntilAsync(async () => (await RunsAsync(bed)).Count(r => r.Round == 1 && r.EndStatus == RunEndStatus.Finished) == 1, "finished");
        await Task.Delay(500);
        Assert.Equal(3, bed.Watcher.Runs.Count);
        Assert.Equal(JobStage.Review, await StageAsync(bed));

        clock.Advance(PauseController.QuotaRetry);
        var result = await running.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(JobStage.Pr, result.Job.Stage);
        Assert.Equal(new[] { RunEndStatus.Quota, RunEndStatus.Finished, RunEndStatus.Finished }.Order(),
            (await RunsAsync(bed)).Where(r => r.Round == 1 && r.Agent != "approver").Select(r => r.EndStatus).Order());
    }

    [Fact]
    public async Task Pause_on_a_warning_above_the_threshold_starts_no_new_run_until_its_resetsAt()
    {
        var clock = new ManualClock();
        using var pause = NewPause(clock, threshold: 0.8);
        var resetsAt = clock.GetUtcNow() + TimeSpan.FromHours(1);
        var warning = new
        {
            stdout = RateLimitedLines($"\"status\":\"allowed_warning\",\"utilization\":0.9,\"resetsAt\":{resetsAt.ToUnixTimeSeconds()}"),
            writeFiles = new[] { new { path = "{jobFolder}/build.md", content = "STATUS: DONE\n\n# Build\n" } },
            commit = true,
            exitCode = 0,
        };
        var bed = await NewBedAsync([warning, Review("security", "PASS"), Review("code", "PASS"), Approver("APPROVE")], pause: pause);

        var running = bed.Stages.RunAsync(bed.Job.Id);
        // The build finishes; the warning, read during it, holds the reviewers.
        await UntilAsync(async () => await StageAsync(bed) == JobStage.Review, "at review");
        await Task.Delay(500);
        Assert.Equal(new QuotaWarning(clock.GetUtcNow(), 0.9, resetsAt, Holds: true), pause.State.Warning);
        Assert.Null(pause.State.Paused);
        Assert.Single(bed.Watcher.Runs);

        clock.Advance(TimeSpan.FromHours(1));
        var result = await running.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(JobStage.Pr, result.Job.Stage);
    }

    [Fact]
    public async Task A_malformed_build_md_sends_the_builder_back_once_then_needs_human()
    {
        var bed = await NewBedAsync([Builder("Done!"), Builder("STATUS: done")]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal("builder: malformed build.md", result.Job.Reason);
        Assert.Equal([1, 2], (await RunsAsync(bed)).Select(r => r.Attempt));
    }

    [Fact]
    public async Task A_missing_decision_md_sends_the_approver_back_once_and_a_valid_one_routes()
    {
        var bed = await NewBedAsync([Builder(), Review("security", "PASS"), Review("code", "PASS"),
            new { stdout = Finished, exitCode = 0 }, Approver("APPROVE")]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal(JobStage.Pr, result.Job.Stage);
        Assert.Equal([1, 2], (await RunsAsync(bed)).Where(r => r.Agent == "approver").Select(r => r.Attempt));
    }

    [Fact]
    public async Task No_routing_reads_the_agents_reply()
    {
        // The reply of every run (the result text of finished.jsonl) is the same; only the files differ, and they
        // alone decide: the same replies lead to blocked here and to pr in the happy path.
        var bed = await NewBedAsync([Builder("STATUS: BLOCKED", "\n- Pass: 1 — Read\n- Reason: which port?\n")]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal(JobStage.Blocked, result.Job.Stage);
        // What the loop gets of a run holds no reply text to route on: only how the run ended.
        Assert.DoesNotContain(typeof(RecordedRun).GetProperties().Concat(typeof(AgentRunOutcome).GetProperties()),
            p => p.Name is "Result" or "Reply" or "Text");
    }

    // --- ticket 25: the job result ----------------------------------------------------------------

    private static string BuildMd(int passed, string round = "") =>
        $"\n# Build\n{round}\n## Test counts\n| | Passed | Failed | Skipped |\n|---|---|---|---|\n| Before | 10 | 0 | 1 |\n| After | {passed} | 0 | 1 |\n";

    [Fact]
    public async Task End_to_end_every_part_of_the_job_result_is_stored_for_a_finished_job()
    {
        // Build, a CHANGES round, a rework, a PASS round, APPROVE, then the real draft PR delivery, then the PR merged.
        const string spec = "```yaml\nchild_specs:\n  - T1\nsources:\n  - ADO #1084 (scope): Hide the server version\n" +
                            "  - ADO #1086 (scope): Remove the header\n  - ADO #1090 (context): Security audit\n```\n";
        var gitHub = new FakeGitHubPullRequests();
        var azureDevOps = new FakeAzureDevOps();
        var bed = await NewBedAsync(
            [Builder(rest: BuildMd(12)), Review("security", "CHANGES"), Review("code", "PASS"),
             // The rework appends its round to build.md (builder.md, Rework rounds).
             Builder(rest: BuildMd(12) + BuildMd(13, "\n## Round 1\n\n| Finding | Answer |\n|---|---|\n| security 1 | fixed |\n")),
             Review("security", "PASS"), Review("code", "PASS"),
             Approver("APPROVE", "- Every Done when line has its proof (build.md, Proof).\n- Diff: 1 file, all in touches\n")],
            specBody: spec,
            delivery: (git, database, status) => new PullRequestDelivery(git, gitHub, azureDevOps, database, status, _paths, new NoSecrets(),
                NullLogger<PullRequestDelivery>.Instance));

        var result = await bed.Stages.RunAsync(bed.Job.Id);
        Assert.Equal((StagesStop.Pr, JobStage.Pr), (result.Stop, result.Job.Stage));
        // Waiting for its PR: no outcome yet.
        Assert.Null(result.Job.Outcome);

        // The poller finds the PR merged (ticket 27): its state is stored with the transition to done.
        gitHub.States[("owner/repo", 17)] = new PullRequestStatus(PullRequestState.Merged, "4f2a9c1e5b7d3f0a8c6e4b2d0f9a7c5e3b1d9f7a");
        PullRequestRecord pr;
        await using (var db = bed.Database.CreateContext())
            pr = await db.PullRequests.AsNoTracking().SingleAsync();
        var state = await JobResults.ReadPullRequestAsync(pr, bed.Job.CodeRepository, gitHub, azureDevOps);
        await bed.Status.TransitionAsync(new JobTransition { JobId = bed.Job.Id, To = JobStage.Done },
            (db, ct) => JobResults.StorePullRequestAsync(db, pr.Url, state, ct));

        await using var read = bed.Database.CreateContext();
        var job = await read.Jobs.AsNoTracking().SingleAsync();
        var worktreeHead = Git(job.Worktree, "rev-parse", "HEAD");
        // Diff and diff stat, commits of the branch.
        Assert.False(string.IsNullOrEmpty(job.Diff));
        Assert.False(string.IsNullOrEmpty(job.DiffStat));
        Assert.Equal(2, job.Commits.Count);
        Assert.Equal(worktreeHead, job.Commits[0].Sha);
        // Test counts, Before and After, of the build and of round 1.
        Assert.Equal([(0, 10, 12), (1, 10, 13)], job.TestCounts.Select(c => (c.Round, c.BeforePassed!.Value, c.AfterPassed!.Value)));
        // Review rounds: each reviewer's verdict, and the number of rework rounds.
        var rounds = await read.ReviewRounds.AsNoTracking().OrderBy(r => r.Number).ToListAsync();
        Assert.Equal([Verdict.Changes, Verdict.Pass], rounds.Select(r => r.Verdicts.Single(v => v.Reviewer == "security").Verdict));
        Assert.Equal(1, job.ReworkRounds);
        // Approver decision.
        Assert.Equal(("APPROVE", "Every Done when line has its proof (build.md, Proof)."), (job.Decision, job.DecisionReason));
        // Outcome and reason.
        Assert.Equal((JobOutcome.Done, (string?)null), (job.Outcome, job.Reason));
        // PR state and merge commit.
        pr = await read.PullRequests.AsNoTracking().SingleAsync();
        Assert.Equal((PullRequestState.Merged, "4f2a9c1e5b7d3f0a8c6e4b2d0f9a7c5e3b1d9f7a"), (pr.State, pr.MergeCommit));
        // Work items: every (scope) one, none of the (context) ones.
        var items = await read.JobWorkItems.AsNoTracking().OrderBy(w => w.ItemId).ToListAsync();
        Assert.Equal(["1084", "1086"], items.Select(w => w.ItemId));
    }

    [Fact]
    public async Task A_blocked_job_stores_its_outcome_and_reason_and_has_no_test_counts_decision_or_PR()
    {
        var bed = await NewBedAsync([Builder("STATUS: BLOCKED", "\n# Build\n\n- Pass: 2 — Plan\n- Reason: the ticket names no port\n")]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        var job = result.Job;
        Assert.Equal((JobOutcome.Blocked, "2 — Plan: the ticket names no port"), (job.Outcome, job.Reason));
        // Missing optional parts are absent, not errors.
        Assert.Empty(job.TestCounts);
        Assert.Null(job.Decision);
        Assert.Null(job.Diff);
        Assert.Empty(job.Commits);
        Assert.Equal(0, job.ReworkRounds);
        await using (var db = bed.Database.CreateContext())
        {
            Assert.Empty(await db.PullRequests.ToListAsync());
            Assert.Empty(await db.JobWorkItems.ToListAsync());
        }

        // Cancelled by a human (ticket 29): the last final transition gives the outcome.
        await bed.Status.TransitionAsync(new JobTransition { JobId = bed.Job.Id, To = JobStage.Cancelled, Kind = JobEventKind.HumanAction, Who = "someone" });
        await using var read = bed.Database.CreateContext();
        Assert.Equal(JobOutcome.Cancelled, (await read.Jobs.AsNoTracking().SingleAsync()).Outcome);
    }

    [Fact]
    public async Task An_escalated_job_stores_the_decision_ESCALATE_with_its_first_reason_and_the_outcome_needs_human()
    {
        var bed = await NewBedAsync([Builder(rest: BuildMd(11)), Review("security", "PASS"), Review("code", "PASS"),
            Approver("ESCALATE", "- A public contract changed: src/Api.cs (build.md, Proof).\n- Diff: 2 files\n")]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        var job = result.Job;
        Assert.Equal(("ESCALATE", "A public contract changed: src/Api.cs (build.md, Proof)."), (job.Decision, job.DecisionReason));
        Assert.Equal((JobOutcome.NeedsHuman, "A public contract changed: src/Api.cs (build.md, Proof)."), (job.Outcome, job.Reason));
        Assert.Equal(11, Assert.Single(job.TestCounts).AfterPassed);
    }

    [Fact]
    public async Task Each_rework_round_is_counted_and_a_job_sent_back_to_work_has_no_outcome()
    {
        var bed = await NewBedAsync([Builder(), Review("security", "CHANGES"), Review("code", "PASS"), Builder(),
            Review("security", "CHANGES"), Review("code", "PASS"), Builder(), Review("security", "CHANGES"), Review("code", "PASS")]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        // Two rework rounds (the limit), then needs-human with its reason.
        Assert.Equal((JobStage.NeedsHuman, 2, JobOutcome.NeedsHuman), (result.Job.Stage, result.Job.ReworkRounds, result.Job.Outcome));
        Assert.Equal("still CHANGES after 2 rework rounds", result.Job.Reason);

        // A human rework (ticket 29) sends it back to work: counted, and no outcome while it runs.
        await bed.Status.TransitionAsync(new JobTransition { JobId = bed.Job.Id, To = JobStage.Rework, Kind = JobEventKind.HumanAction, Who = "someone" });
        await using var db = bed.Database.CreateContext();
        var job = await db.Jobs.AsNoTracking().SingleAsync();
        Assert.Equal((3, (JobOutcome?)null), (job.ReworkRounds, job.Outcome));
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
