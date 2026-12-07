using System.Diagnostics;
using System.Text.Json;
using Jidota.Agents;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Jobs;
using Jidota.Recording;
using Jidota.Tests.Agents;
using Jidota.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Tests.Jobs;

// Ticket 29: run, approve, rework and cancel, with a real PostgreSQL (Testcontainers), real git on a bare origin, the
// Project and the PR hosts in memory, and FakeClaude playing each agent from a scenario list, one scenario per call in order.
[Trait("Category", "Integration")]
public sealed class HumanActionsTests : IClassFixture<PostgresFixture>, IDisposable
{
    private const string Finished = "Fixtures/stream-json/finished.jsonl";

    private readonly PostgresFixture _postgres;
    private readonly string _root = Directory.CreateTempSubdirectory("jidota-human-actions-").FullName;
    private readonly string _codeRepo;
    private readonly JidotaPaths _paths;
    private readonly FakeProject _project = new();
    private readonly FakeGitHubPullRequests _pullRequests = new();
    private readonly string _scenario;

    public HumanActionsTests(PostgresFixture postgres)
    {
        _postgres = postgres;
        _paths = new JidotaPaths(Path.Combine(_root, "data"));
        _codeRepo = TestOrigin.Create(_root, "repo");
        _scenario = Path.Combine(_root, "scenario.json");
        _project.Items.Add(SchedulerBoard.Spec());
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal); // git writes its objects read-only
        Directory.Delete(_root, recursive: true);
    }

    // --- scenarios ------------------------------------------------------------------------------

    private static object Agent(string file, string content, bool commit = false) => new
    {
        stdout = Finished,
        writeFiles = new[] { new { path = file, content } },
        commit,
        exitCode = 0,
    };

    private static object Builder(string firstLine = "STATUS: DONE", string rest = "\n# Build\n") =>
        Agent("{jobFolder}/build.md", firstLine + "\n" + rest, commit: true);

    private static object Blocked => Builder("STATUS: BLOCKED", "\n# Build\n\n- Pass: 1\n- Reason: which API?\n- Question: which API?\n");

    // Reviewers start together: each scenario writes its own reviewer's file, whichever process takes it.
    private static object Review(string reviewer, string verdict) =>
        Agent("{roundFolder}/review-" + reviewer + ".md", $"VERDICT: {verdict}\n\n# Review\n");

    private static object Approver(string decision) => Agent("{jobFolder}/decision.md", decision + "\n\n- Every Done when line has its proof.\n");

    private static readonly object Hang = new { hang = true };

    // --- bed ------------------------------------------------------------------------------------

    private sealed record Bed(HumanActions Actions, JobRunner Runner, Scheduler Setup, JidotaDatabase Database, StatusWriter Status, GitHost Git);

    private sealed class NoSecrets : IRefreshingSecretMasker
    {
        public string Mask(string text) => text;

        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private async Task<Bed> NewBedAsync(params object[] scenarios)
    {
        File.WriteAllText(_scenario, JsonSerializer.Serialize(scenarios));
        var database = new JidotaDatabase(await _postgres.NewDatabaseAsync(), SecretSet.Empty);
        await database.MigrateAsync();
        var config = new JidotaConfig
        {
            Project = "owner/2", IssuesRepository = "owner/specs",
            Postgres = new PostgresConnection { Host = "127.0.0.1", Port = 5433, Database = "jidota", User = "jidota" },
            ClonesFolder = _paths.DefaultClonesFolder,
        };

        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);
        var retry = new CliRetry(runner, NullLogger<CliRetry>.Instance, new CliRetryOptions { BaseDelay = TimeSpan.FromMilliseconds(10) });
        var git = new GitHost(runner, retry, new GitFolders(_paths.DefaultClonesFolder, _paths.WorktreesFolder));
        var gitHubProject = new GitHubProject("owner", 2);
        var status = new StatusWriter(_project, gitHubProject, database, NullLogger<StatusWriter>.Instance);
        var creation = new JobCreation(git, database, status, _paths, NullLogger<JobCreation>.Instance);

        var launcher = new AgentLauncher(_paths, config, database, new NoSecrets(), git, runner, new AgentLauncherOptions
        {
            ClaudeExecutable = FakeClaudeTests.Executable,
            RunDuration = TimeSpan.FromSeconds(60),
            // No Claude account and no network, as in the FakeClaude tests.
            Environment = new Dictionary<string, string?>
            {
                ["FAKE_CLAUDE_SCENARIO"] = _scenario,
                ["CLAUDE_CODE_OAUTH_TOKEN"] = null,
                ["ANTHROPIC_API_KEY"] = null,
                ["HTTP_PROXY"] = "http://127.0.0.1:9",
                ["HTTPS_PROXY"] = "http://127.0.0.1:9",
            },
        }, NullLogger<AgentLauncher>.Instance);
        var delivery = new PullRequestDelivery(git, _pullRequests, new FakeAzureDevOps(), database, status, _paths, new NoSecrets(),
            NullLogger<PullRequestDelivery>.Instance);
        var pause = new PauseController(config, NullLogger<PauseController>.Instance);
        var stages = new AgentStages(launcher, database, status, config, _paths, pause, delivery, NullLogger<AgentStages>.Instance);
        var jobRunner = new JobRunner(stages, NullLogger<JobRunner>.Instance);

        var scheduler = new Scheduler(creation, _project, database, status, config, NullLogger<Scheduler>.Instance, jobRunner);
        // Jobs put at a given stage by the tests themselves: created without a runner, so nothing runs on its own.
        var setup = new Scheduler(creation, _project, database, status, config, NullLogger<Scheduler>.Instance);
        var actions = new HumanActions(scheduler, jobRunner, delivery, status, git, _project, new FakeAzureDevOps(), gitHubProject, database, config,
            _paths, NullLogger<HumanActions>.Instance);
        return new Bed(actions, jobRunner, setup, database, status, git);
    }

    private ProjectItem AddTicket(string id, string? status = ProjectStatus.Ready, string[]? dependsOn = null, string? title = null)
    {
        var item = SchedulerBoard.Ticket(id, status, _codeRepo, touches: [$"src/{id}/"], dependsOn: dependsOn, title: title);
        _project.Items.Add(item);
        return item;
    }

    /// <summary>A job for <paramref name="ticket"/>, created by the poll's path (no runner), then moved to <paramref name="stage"/>.</summary>
    private async Task<Job> JobAtAsync(Bed bed, ProjectItem ticket, JobStage stage, int? round = null, string? reason = null)
    {
        var started = Assert.IsType<SchedulerDecision.Started>(await bed.Setup.StartAsync(ticket, [.. _project.Items]));
        if (stage != JobStage.Build)
            await bed.Status.TransitionAsync(new JobTransition { JobId = started.Job.Id, To = stage, Round = round, Reason = reason });
        return (await JobAsync(bed, started.Job.Id))!;
    }

    private static async Task<Job?> JobAsync(Bed bed, string jobId)
    {
        await using var db = bed.Database.CreateContext();
        return await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId);
    }

    private static async Task<List<JobEvent>> HumanEventsAsync(Bed bed)
    {
        await using var db = bed.Database.CreateContext();
        return await db.JobEvents.AsNoTracking().Where(e => e.Kind == JobEventKind.HumanAction).OrderBy(e => e.Id).ToListAsync();
    }

    private static async Task<List<AgentRun>> RunsAsync(Bed bed)
    {
        await using var db = bed.Database.CreateContext();
        return await db.AgentRuns.AsNoTracking().OrderBy(r => r.Id).ToListAsync();
    }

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

    private static async Task UntilStageAsync(Bed bed, string jobId, JobStage stage) =>
        await UntilAsync(async () => (await JobAsync(bed, jobId))!.Stage == stage && !bed.Runner.IsActive(jobId), $"at {stage}");

    private sealed record Call(string[] Args, string WorkingDirectory, int ProcessId);

    private List<Call>? Calls()
    {
        try
        {
            return JsonSerializer.Deserialize<List<Call>>(File.ReadAllText(_scenario + ".argv.json"), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            return null; // not written yet, or being written
        }
    }

    private static bool Exited(int pid)
    {
        try
        {
            return Process.GetProcessById(pid).HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private string Git(string folder, params string[] arguments)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)}: {process.StandardError.ReadToEnd()}");
        return output.Trim();
    }

    // --- run ------------------------------------------------------------------------------------

    [Fact]
    public async Task Run_of_a_Ready_ticket_starts_it_and_its_job_runs_on_its_own()
    {
        var bed = await NewBedAsync(Builder(), Review("security", "PASS"), Review("code", "PASS"), Approver("APPROVE"));
        var t1 = AddTicket("T1");

        var result = await bed.Actions.RunAsync(t1.Content.Url!);

        Assert.Equal((ActionStatus.Accepted, 0, 202), (result.Status, result.ExitCode, result.HttpStatus));
        var job = result.Job!;
        // The job starts its builder at once, and goes on to its draft PR.
        await UntilStageAsync(bed, job.Id, JobStage.Pr);
        Assert.Single(_pullRequests.Created);
        var created = Assert.Single(await HumanEventsAsync(bed));
        Assert.Equal((job.Id, (JobStage?)null, (JobStage?)JobStage.Created, Environment.UserName, (string?)null),
            (created.JobId, created.FromStage, created.ToStage, created.Who, created.Note));
        Assert.True(DateTimeOffset.UtcNow - created.Time < TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task Run_of_a_Todo_ticket_is_not_eligible_exit_4()
    {
        var bed = await NewBedAsync();
        var t1 = AddTicket("T1", ProjectStatus.Todo);

        var result = await bed.Actions.RunAsync(t1.Content.Url!);

        Assert.Equal((ActionStatus.NotEligible, 4, 422), (result.Status, result.ExitCode, result.HttpStatus));
        Assert.Equal($"the Status is {ProjectStatus.Todo}, not {ProjectStatus.Ready}", result.Message);
        Assert.Empty(await HumanEventsAsync(bed));
    }

    [Fact]
    public async Task Run_of_a_ticket_with_a_dependency_not_Done_is_exit_4_with_the_dependencies()
    {
        var bed = await NewBedAsync();
        AddTicket("T1", ProjectStatus.InReview);
        var t2 = AddTicket("T2", dependsOn: ["T1"]);

        var result = await bed.Actions.RunAsync(t2.Content.Url!);

        Assert.Equal(4, result.ExitCode);
        var dependency = Assert.Single(result.Dependencies);
        Assert.Equal(("T1", SchedulerBoard.Url(51), (string?)ProjectStatus.InReview), (dependency.DependsOn, dependency.Ticket, dependency.Status));
    }

    [Fact]
    public async Task Run_of_a_ticket_with_an_open_job_is_exit_3()
    {
        var bed = await NewBedAsync();
        var t1 = AddTicket("T1");
        var job = await JobAtAsync(bed, t1, JobStage.NeedsHuman);

        var result = await bed.Actions.RunAsync(t1.Content.Url!);

        Assert.Equal((ActionStatus.Conflict, 3, 409), (result.Status, result.ExitCode, result.HttpStatus));
        Assert.Equal($"the ticket already has an open job, {job.Id}", result.Message);
    }

    [Fact]
    public async Task Run_of_a_HUMAN_ticket_is_exit_2()
    {
        var bed = await NewBedAsync();
        var t1 = AddTicket("T1", title: "[HUMAN] Sign the contract");

        var result = await bed.Actions.RunAsync(t1.Content.Url!);

        Assert.Equal((ActionStatus.HumanTicket, 2, 422), (result.Status, result.ExitCode, result.HttpStatus));
    }

    [Fact]
    public async Task Run_when_no_slot_is_free_is_busy_exit_5()
    {
        var bed = await NewBedAsync();
        // Three jobs at build fill the slots.
        foreach (var id in new[] { "T1", "T2", "T3" })
            await JobAtAsync(bed, AddTicket(id), JobStage.Build);
        var t4 = AddTicket("T4");

        var result = await bed.Actions.RunAsync(t4.Content.Url!);

        Assert.Equal((ActionStatus.Busy, 5, 409), (result.Status, result.ExitCode, result.HttpStatus));
    }

    [Fact]
    public async Task Run_of_an_issue_not_in_the_Project_is_404()
    {
        var bed = await NewBedAsync();

        var result = await bed.Actions.RunAsync(SchedulerBoard.Url(99));

        Assert.Equal((ActionStatus.NotFound, 1, 404), (result.Status, result.ExitCode, result.HttpStatus));
    }

    [Fact]
    public async Task Run_of_a_spec_starts_each_of_its_tickets_that_meets_the_rules()
    {
        var bed = await NewBedAsync(Blocked);
        var t1 = AddTicket("T1");
        var t2 = AddTicket("T2", ProjectStatus.Todo);

        var result = await bed.Actions.RunAsync(SchedulerBoard.SpecUrl);

        Assert.Equal((ActionStatus.Accepted, 0), (result.Status, result.ExitCode));
        Assert.Collection(result.Decisions,
            d => Assert.Equal(t1.Content.Url, Assert.IsType<SchedulerDecision.Started>(d).Ticket),
            d => Assert.Equal(t2.Content.Url, Assert.IsType<SchedulerDecision.NotReady>(d).Ticket));
        var job = ((SchedulerDecision.Started)result.Decisions[0]).Job;
        await UntilStageAsync(bed, job.Id, JobStage.Blocked);
        Assert.Equal(job.Id, Assert.Single(await HumanEventsAsync(bed)).JobId);
    }

    // --- approve --------------------------------------------------------------------------------

    [Fact]
    public async Task Approve_of_a_needs_human_job_opens_its_draft_PR()
    {
        var bed = await NewBedAsync();
        var job = await JobAtAsync(bed, AddTicket("T1"), JobStage.NeedsHuman, reason: "approver: ESCALATE");

        var result = await bed.Actions.ApproveAsync(job.Id);

        Assert.Equal((ActionStatus.Done, 0, 200), (result.Status, result.ExitCode, result.HttpStatus));
        Assert.Equal(JobStage.Pr, result.Job!.Stage);
        var pr = Assert.Single(_pullRequests.Created);
        Assert.Equal(job.Branch, pr.Head);
        // Approved as it is: no escalation on top.
        Assert.DoesNotContain("Escalated", pr.Body);
        Assert.Equal(ProjectStatus.InReview, _project.StatusOf(job.TicketUrl));
        var approved = Assert.Single(await HumanEventsAsync(bed), e => e.ToStage == JobStage.Pr);
        Assert.Equal((JobStage.NeedsHuman, Environment.UserName, (string?)null), (approved.FromStage, approved.Who, approved.Note));
    }

    [Fact]
    public async Task Approve_of_a_build_job_is_exit_3()
    {
        var bed = await NewBedAsync();
        var job = await JobAtAsync(bed, AddTicket("T1"), JobStage.Build);

        var result = await bed.Actions.ApproveAsync(job.Id);

        Assert.Equal((ActionStatus.Conflict, 3, 409), (result.Status, result.ExitCode, result.HttpStatus));
        Assert.Equal($"job {job.Id} is at build: approve needs a needs-human job", result.Message);
        Assert.Empty(_pullRequests.Created);
        Assert.DoesNotContain(await HumanEventsAsync(bed), e => e.ToStage == JobStage.Pr);
    }

    [Fact]
    public async Task Approve_of_an_unknown_job_is_404()
    {
        var bed = await NewBedAsync();

        var result = await bed.Actions.ApproveAsync("9-T9-none");

        Assert.Equal((ActionStatus.NotFound, 1, 404), (result.Status, result.ExitCode, result.HttpStatus));
    }

    // --- rework ---------------------------------------------------------------------------------

    [Fact]
    public async Task Rework_writes_review_human_resets_the_count_and_runs_a_full_review_round()
    {
        // After the human round 3: round 4 asks for changes, which would be a third rework without the reset; round 5 passes.
        var bed = await NewBedAsync(Builder(), Review("security", "CHANGES"), Review("code", "PASS"), Builder(), Review("security", "PASS"),
            Review("code", "PASS"), Approver("APPROVE"));
        var job = await JobAtAsync(bed, AddTicket("T1"), JobStage.NeedsHuman, round: 2, reason: "still CHANGES after 2 rework rounds");
        await bed.Database.InTransactionAsync((db, _) =>
        {
            foreach (var number in new[] { 1, 2 })
                db.ReviewRounds.Add(new ReviewRound
                {
                    JobId = job.Id, Number = number,
                    Verdicts = [new ReviewerVerdict { Reviewer = "security", Verdict = Verdict.Changes }, new ReviewerVerdict { Reviewer = "code", Verdict = Verdict.Pass }],
                });
            return Task.CompletedTask;
        });
        const string note = "Use the v2 endpoint; keep `#41` as it is.";

        var result = await bed.Actions.ReworkAsync(job.Id, note);

        Assert.Equal((ActionStatus.Accepted, 0, 202), (result.Status, result.ExitCode, result.HttpStatus));
        Assert.Equal((JobStage.Rework, 3), (result.Job!.Stage, result.Job.Round));
        var jobFolder = JobFiles.JobFolder(_paths, job.Id);
        Assert.Equal("VERDICT: CHANGES\n\n# Human review — round 3\n\n1. " + note + "\n",
            File.ReadAllText(Path.Combine(jobFolder, "round-3", "review-human.md")));

        await UntilStageAsync(bed, job.Id, JobStage.Pr);
        await using (var db = bed.Database.CreateContext())
        {
            var rounds = await db.ReviewRounds.AsNoTracking().Where(r => r.JobId == job.Id).OrderBy(r => r.Number).ToListAsync();
            Assert.Equal([(1, false), (2, false), (3, true), (4, false), (5, false)], rounds.Select(r => (r.Number, r.Human)));
            Assert.Equal(["human"], rounds[2].Verdicts.Select(v => v.Reviewer));
        }
        // The builder resumed on round 3, then a full review round 4: every configured reviewer.
        var runs = await RunsAsync(bed);
        Assert.Contains(runs, r => r.Agent == "builder" && r.Round == 3);
        Assert.Equal(["code-reviewer", "security-reviewer"], runs.Where(r => r.Round == 4 && r.Agent != "builder").Select(r => r.Agent).Order());
        Assert.False(File.Exists(Path.Combine(jobFolder, "round-4", "review-human.md")));

        var rework = Assert.Single(await HumanEventsAsync(bed), e => e.ToStage == JobStage.Rework);
        Assert.Equal((JobStage.NeedsHuman, Environment.UserName, note), (rework.FromStage, rework.Who, rework.Note));
    }

    [Fact]
    public async Task Rework_of_a_pr_job_runs_even_with_every_slot_taken_and_puts_its_ticket_back_to_In_Progress()
    {
        var bed = await NewBedAsync(Hang);
        var job = await JobAtAsync(bed, AddTicket("T1"), JobStage.Pr, round: 1);
        Assert.Equal(ProjectStatus.InReview, _project.StatusOf(job.TicketUrl));
        // Three jobs at build take every slot.
        foreach (var id in new[] { "T2", "T3", "T4" })
            await JobAtAsync(bed, AddTicket(id), JobStage.Build);

        var result = await bed.Actions.ReworkAsync(job.Id, "Rename the flag.");

        Assert.Equal(ActionStatus.Accepted, result.Status);
        Assert.Equal(ProjectStatus.InProgress, _project.StatusOf(job.TicketUrl));
        await UntilAsync(() => Task.FromResult(Calls() is { Count: 1 }), "builder started");
        Assert.Contains($"Round folder: {JobFiles.RoundFolder(JobFiles.JobFolder(_paths, job.Id), 2)}", string.Join(' ', Calls()![0].Args));
        // Stopped here by a cancel.
        Assert.Equal(ActionStatus.Done, (await bed.Actions.CancelAsync(job.Id)).Status);
    }

    [Fact]
    public async Task Rework_while_a_run_is_active_is_exit_3()
    {
        var bed = await NewBedAsync();
        var job = await JobAtAsync(bed, AddTicket("T1"), JobStage.NeedsHuman);
        await bed.Database.InTransactionAsync((db, _) =>
        {
            db.AgentRuns.Add(new AgentRun
            {
                JobId = job.Id, Agent = "builder", Round = 0, SessionId = Guid.NewGuid(), StartRepository = job.CodeRepository,
                StartHead = "0000000", StartClean = true, Attempt = 1, EndStatus = RunEndStatus.Running, StartedAt = DateTimeOffset.UtcNow,
            });
            return Task.CompletedTask;
        });

        var result = await bed.Actions.ReworkAsync(job.Id, "Try again.");

        Assert.Equal((ActionStatus.Conflict, 3), (result.Status, result.ExitCode));
        Assert.Equal($"a run of job {job.Id} is active", result.Message);
        Assert.False(Directory.Exists(Path.Combine(JobFiles.JobFolder(_paths, job.Id), "round-1")));
        Assert.Equal(ActionStatus.Conflict, (await bed.Actions.ApproveAsync(job.Id)).Status);
    }

    [Fact]
    public async Task Rework_of_a_build_job_is_exit_3_and_writes_nothing()
    {
        var bed = await NewBedAsync();
        var job = await JobAtAsync(bed, AddTicket("T1"), JobStage.Build);

        var result = await bed.Actions.ReworkAsync(job.Id, "Try again.");

        Assert.Equal((ActionStatus.Conflict, 3), (result.Status, result.ExitCode));
        Assert.False(Directory.Exists(Path.Combine(JobFiles.JobFolder(_paths, job.Id), "round-1")));
        Assert.Empty(await HumanEventsAsync(bed));
    }

    // --- cancel ---------------------------------------------------------------------------------

    [Fact]
    public async Task Cancel_during_a_run_kills_it_closes_the_PR_removes_the_worktree_and_keeps_the_branch()
    {
        var bed = await NewBedAsync(Hang);
        var t1 = AddTicket("T1");
        var job = (await bed.Actions.RunAsync(t1.Content.Url!)).Job!;
        await UntilAsync(() => Task.FromResult(Calls() is { Count: 1 }), "builder started");
        var pid = Calls()![0].ProcessId;
        // A draft PR left open by an earlier delivery.
        await bed.Database.InTransactionAsync((db, _) =>
        {
            db.PullRequests.Add(new PullRequestRecord { JobId = job.Id, Host = PullRequestHost.GitHub, Number = 17, Url = "https://github.com/owner/repo/pull/17" });
            return Task.CompletedTask;
        });

        var result = await bed.Actions.CancelAsync(job.Id);

        Assert.Equal((ActionStatus.Done, 0, 200), (result.Status, result.ExitCode, result.HttpStatus));
        Assert.Empty(result.Kept);
        Assert.Equal(JobStage.Cancelled, result.Job!.Stage);
        Assert.True(Exited(pid), "the claude process is still running");
        Assert.False(bed.Runner.IsActive(job.Id));
        Assert.Equal([RunEndStatus.Cancelled], (await RunsAsync(bed)).Select(r => r.EndStatus));
        Assert.Equal([("owner/repo", 17)], _project.ClosedPullRequests);
        await using (var db = bed.Database.CreateContext())
            Assert.Equal(PullRequestState.Closed, (await db.PullRequests.SingleAsync()).State);
        Assert.False(Directory.Exists(job.Worktree));
        Assert.Equal(job.Branch, Git(bed.Git.ClonePath(_codeRepo), "branch", "--list", job.Branch, "--format=%(refname:short)"));
        Assert.Equal(ProjectStatus.Todo, _project.StatusOf(job.TicketUrl));
        var cancelled = Assert.Single(await HumanEventsAsync(bed), e => e.ToStage == JobStage.Cancelled);
        Assert.Equal((JobStage.Build, Environment.UserName, (string?)null), (cancelled.FromStage, cancelled.Who, cancelled.Note));
    }

    [Fact]
    public async Task Cancel_keeps_a_worktree_with_uncommitted_changes_and_says_why()
    {
        var bed = await NewBedAsync();
        var job = await JobAtAsync(bed, AddTicket("T1"), JobStage.NeedsHuman);
        File.WriteAllText(Path.Combine(job.Worktree, "README.md"), "changed by hand\n");

        var result = await bed.Actions.CancelAsync(job.Id);

        Assert.Equal(ActionStatus.Done, result.Status);
        Assert.Equal(JobStage.Cancelled, result.Job!.Stage);
        var kept = Assert.Single(result.Kept);
        Assert.StartsWith($"worktree {job.Worktree} kept: ", kept);
        Assert.Contains(kept, result.Message);
        Assert.Equal("changed by hand\n", File.ReadAllText(Path.Combine(job.Worktree, "README.md")));
    }

    [Fact]
    public async Task Cancel_of_a_cancelled_job_is_exit_3()
    {
        var bed = await NewBedAsync();
        var job = await JobAtAsync(bed, AddTicket("T1"), JobStage.NeedsHuman);
        Assert.Equal(ActionStatus.Done, (await bed.Actions.CancelAsync(job.Id)).Status);

        var result = await bed.Actions.CancelAsync(job.Id);

        Assert.Equal((ActionStatus.Conflict, 3, 409), (result.Status, result.ExitCode, result.HttpStatus));
        Assert.Single(await HumanEventsAsync(bed), e => e.ToStage == JobStage.Cancelled);
    }

    [Fact]
    public async Task Each_action_leaves_one_human_event_with_who_when_and_note()
    {
        var bed = await NewBedAsync(Hang);
        var job = await JobAtAsync(bed, AddTicket("T1"), JobStage.NeedsHuman);
        var before = DateTimeOffset.UtcNow.AddSeconds(-5);

        await bed.Actions.ApproveAsync(job.Id);
        await bed.Actions.ReworkAsync(job.Id, "Add the missing test.");
        await UntilAsync(() => Task.FromResult(Calls() is { Count: 1 }), "builder started");
        await bed.Actions.CancelAsync(job.Id);

        var events = await HumanEventsAsync(bed);
        Assert.Equal([(JobStage.Pr, (string?)null), (JobStage.Rework, "Add the missing test."), (JobStage.Cancelled, null)],
            events.Select(e => (e.ToStage!.Value, e.Note)));
        Assert.All(events, e => Assert.Equal(Environment.UserName, e.Who));
        Assert.All(events, e => Assert.InRange(e.Time, before, DateTimeOffset.UtcNow.AddSeconds(5)));
    }
}
