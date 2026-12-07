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

    private sealed record Bed(AgentStages Stages, JidotaDatabase Database, Job Job, Watcher Watcher, FakePause Pause, FakeDelivery Delivery);

    private sealed class FakePause : IPauseController
    {
        public List<(string JobId, AgentRunOutcome Run)> Reports { get; } = [];

        public Task ReportAsync(string jobId, AgentRunOutcome run, CancellationToken cancellationToken = default)
        {
            Reports.Add((jobId, run));
            return Task.CompletedTask;
        }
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

    private async Task<Bed> NewBedAsync(object[] scenarios, TimeSpan? runDuration = null)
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
            await creation.RunAsync(new JobRequest(ticket, T1Url, TicketBody(), SpecUrl, "The spec", "The spec body.\n", [])));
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
        }, NullLogger<AgentLauncher>.Instance);

        var pause = new FakePause();
        var delivery = new FakeDelivery(() => database);
        var stages = new AgentStages(launcher, database, status, config, _paths, pause, delivery, NullLogger<AgentStages>.Instance);
        return new Bed(stages, database, created.Job, watcher, pause, delivery);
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

    [Fact]
    public async Task A_quota_run_is_reported_to_the_pause_and_the_job_stays_at_its_stage()
    {
        var rejected = Path.Combine(_root, "rejected.jsonl");
        // The lines of a finished run, with a rejected rate-limit event before its result.
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "stream-json", "finished.jsonl")).ToList();
        lines.Insert(lines.Count - 1, """{"type":"rate_limit_event","rate_limit_info":{"status":"rejected","resetsAt":1900000000}}""");
        File.WriteAllLines(rejected, lines);
        var bed = await NewBedAsync([new { stdout = rejected, exitCode = 0 }]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal(StagesStop.Paused, result.Stop);
        Assert.Equal(JobStage.Build, result.Job.Stage);
        var report = Assert.Single(bed.Pause.Reports);
        Assert.Equal((bed.Job.Id, RunEndStatus.Quota), (report.JobId, report.Run.EndStatus));
        Assert.Equal([JobStage.Created, JobStage.Build], Stages(await TransitionsAsync(bed)));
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
    public async Task An_auth_run_is_reported_to_the_pause_and_the_job_stays_at_its_stage()
    {
        var bed = await NewBedAsync([new { stdout = "Fixtures/stream-json/auth.jsonl", exitCode = 1 }]);

        var result = await bed.Stages.RunAsync(bed.Job.Id);

        Assert.Equal((StagesStop.Paused, JobStage.Build), (result.Stop, result.Job.Stage));
        Assert.Equal(RunEndStatus.Auth, Assert.Single(bed.Pause.Reports).Run.EndStatus);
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
