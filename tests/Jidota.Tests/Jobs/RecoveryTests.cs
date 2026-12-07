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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Tests.Jobs;

// Ticket 30: the start of an instance (lock, recovery) and the drain stop, with a real PostgreSQL (Testcontainers), real
// git on a bare origin, the Project and the PR hosts in memory, and FakeClaude playing each agent from a scenario list, one
// scenario per call in order, across instances. Each instance is a real host in the process, with its own runner, stages and
// recovery on the one database, as two successive `serve` processes would be.
[Trait("Category", "Integration")]
public sealed class RecoveryTests : IClassFixture<PostgresFixture>, IDisposable
{
    private const string Finished = "Fixtures/stream-json/finished.jsonl";

    private readonly PostgresFixture _postgres;
    private readonly string _root = Directory.CreateTempSubdirectory("jidota-recovery-").FullName;
    private readonly string _codeRepo;
    private readonly JidotaPaths _paths;
    private readonly FakeProject _project = new();
    private readonly FakeGitHubPullRequests _pullRequests = new();
    private readonly string _scenario;
    private readonly List<IHost> _hosts = [];

    private readonly JidotaConfig _config;

    public RecoveryTests(PostgresFixture postgres)
    {
        _postgres = postgres;
        _paths = new JidotaPaths(Path.Combine(_root, "data"));
        _codeRepo = TestOrigin.Create(_root, "repo");
        _scenario = Path.Combine(_root, "scenario.json");
        _project.Items.Add(SchedulerBoard.Spec());
        _config = new JidotaConfig
        {
            Project = "owner/2", IssuesRepository = "owner/specs",
            Postgres = new PostgresConnection { Host = "127.0.0.1", Port = 5433, Database = "jidota", User = "jidota" },
            ClonesFolder = _paths.DefaultClonesFolder,
        };
    }

    public void Dispose()
    {
        foreach (var host in _hosts)
        {
            try
            {
                host.StopAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            }
            catch (Exception e) when (e is ObjectDisposedException or OperationCanceledException)
            {
            }
        }
        foreach (var pid in Calls()?.Select(c => c.ProcessId) ?? [])
            Kill(pid);
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal); // git writes its objects read-only
        Directory.Delete(_root, recursive: true);
    }

    // --- scenarios ------------------------------------------------------------------------------

    private static object Agent(string file, string content, bool commit = false, int lineDelayMs = 0) => new
    {
        stdout = Finished,
        lineDelayMs,
        writeFiles = new[] { new { path = file, content } },
        commit,
        exitCode = 0,
    };

    private static object Builder(int lineDelayMs = 0) => Agent("{jobFolder}/build.md", "STATUS: DONE\n\n# Build\n", commit: true, lineDelayMs);

    private static object Review(string reviewer, string verdict) =>
        Agent("{roundFolder}/review-" + reviewer + ".md", $"VERDICT: {verdict}\n\n# Review\n");

    private static object Approver(string decision) => Agent("{jobFolder}/decision.md", decision + "\n\n- Every Done when line has its proof.\n");

    private static readonly object Hang = new { hang = true };

    private void Scenarios(params object[] scenarios) => File.WriteAllText(_scenario, JsonSerializer.Serialize(scenarios));

    // --- beds -----------------------------------------------------------------------------------

    private sealed class NoSecrets : IRefreshingSecretMasker
    {
        public string Mask(string text) => text;

        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>
    /// The process runner of an instance's agent runs. <see cref="Freeze"/> plays the death of jidota: a run in progress, or
    /// one asked for later, never returns to the launcher, so its row is never closed and nothing after it runs.
    /// </summary>
    private sealed class Freezable(IProcessRunner inner) : IProcessRunner
    {
        private readonly TaskCompletionSource _frozen = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Freeze() => _frozen.TrySetResult();

        public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            var run = _frozen.Task.IsCompleted ? null : inner.RunAsync(request, cancellationToken);
            if (run is null || await Task.WhenAny(run, _frozen.Task) != run)
                await Task.Delay(Timeout.Infinite, CancellationToken.None);
            return await run!;
        }
    }

    /// <summary>The objects of the database that create and move jobs outside any instance (no runner: nothing runs).</summary>
    private sealed record Setup(JidotaDatabase Database, Scheduler Scheduler, StatusWriter Status, JobCreation Creation, GitHost Git);

    private sealed record Instance(IHost Host, JobRunner Runner, DrainStop Drain, Scheduler Scheduler, Freezable Agents);

    private async Task<Setup> NewSetupAsync(bool migrate = true)
    {
        var database = new JidotaDatabase(await _postgres.NewDatabaseAsync(), SecretSet.Empty);
        if (migrate)
            await database.MigrateAsync();
        var git = NewGit();
        var status = new StatusWriter(_project, new GitHubProject("owner", 2), database, NullLogger<StatusWriter>.Instance);
        var creation = new JobCreation(git, database, status, _paths, NullLogger<JobCreation>.Instance);
        var scheduler = new Scheduler(creation, _project, database, status, _config, NullLogger<Scheduler>.Instance);
        return new Setup(database, scheduler, status, creation, git);
    }

    private GitHost NewGit()
    {
        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);
        var retry = new CliRetry(runner, NullLogger<CliRetry>.Instance, new CliRetryOptions { BaseDelay = TimeSpan.FromMilliseconds(10) });
        return new GitHost(runner, retry, new GitFolders(_paths.DefaultClonesFolder, _paths.WorktreesFolder));
    }

    /// <summary>One `serve`: its own objects on <paramref name="database"/>, started as a host (lock, then recovery).</summary>
    private async Task<Instance> StartAsync(JidotaDatabase database)
    {
        var git = NewGit();
        var gitHubProject = new GitHubProject("owner", 2);
        var status = new StatusWriter(_project, gitHubProject, database, NullLogger<StatusWriter>.Instance);
        var creation = new JobCreation(git, database, status, _paths, NullLogger<JobCreation>.Instance);
        var agents = new Freezable(new ProcessRunner(NullLogger<ProcessRunner>.Instance));
        var launcher = new AgentLauncher(_paths, _config, database, new NoSecrets(), git, agents, new AgentLauncherOptions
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
        var pause = new PauseController(_config, NullLogger<PauseController>.Instance);
        var stop = new StopSignal();
        var stages = new AgentStages(launcher, database, status, _config, _paths, pause, delivery, NullLogger<AgentStages>.Instance, stop);
        var runner = new JobRunner(stages, NullLogger<JobRunner>.Instance, stop);
        var scheduler = new Scheduler(creation, _project, database, status, _config, NullLogger<Scheduler>.Instance, runner, stop);
        var recovery = new Recovery(database, SecretSet.Empty, creation, delivery, status, git, _project, gitHubProject, runner,
            NullLogger<Recovery>.Instance);

        var builder = new HostApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton(sp => new DrainStop(stop, runner, sp.GetRequiredService<IHostApplicationLifetime>(), NullLogger<DrainStop>.Instance));
        builder.Services.AddHostedService(_ => new InstanceService(database, recovery, NullLogger<InstanceService>.Instance));
        var host = builder.Build();
        _hosts.Add(host);
        await host.StartAsync();
        return new Instance(host, runner, host.Services.GetRequiredService<DrainStop>(), scheduler, agents);
    }

    /// <summary>
    /// jidota dies during a run (a crash, a kill, a reboot): its process stops at once, the agent's process with it, and its
    /// session ends, which releases the advisory lock. Nothing closes the run.
    /// </summary>
    private static async Task KillAsync(Instance instance, int pid)
    {
        instance.Agents.Freeze();
        Kill(pid);
        // The lock is released as the session of a dead process would be; StopAsync of the host waits for no loop.
        await instance.Host.StopAsync();
    }

    private ProjectItem AddTicket(string id, string? status = ProjectStatus.Ready)
    {
        var item = SchedulerBoard.Ticket(id, status, _codeRepo, touches: [$"src/{id}/"]);
        _project.Items.Add(item);
        return item;
    }

    /// <summary>A job for <paramref name="ticket"/>, created by the poll's path with no runner, then moved to <paramref name="stage"/>.</summary>
    private async Task<Job> JobAtAsync(Setup setup, ProjectItem ticket, JobStage stage, int? round = null, string? reason = null)
    {
        var started = Assert.IsType<SchedulerDecision.Started>(await setup.Scheduler.StartAsync(ticket, [.. _project.Items]));
        if (stage != JobStage.Build)
            await setup.Status.TransitionAsync(new JobTransition { JobId = started.Job.Id, To = stage, Round = round, Reason = reason });
        return (await JobAsync(setup.Database, started.Job.Id))!;
    }

    private static async Task<Job?> JobAsync(JidotaDatabase database, string jobId)
    {
        await using var db = database.CreateContext();
        return await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId);
    }

    private static async Task<List<AgentRun>> RunsAsync(JidotaDatabase database)
    {
        await using var db = database.CreateContext();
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

    private static Task UntilStageAsync(JidotaDatabase database, Instance instance, string jobId, JobStage stage) =>
        UntilAsync(async () => (await JobAsync(database, jobId))!.Stage == stage && !instance.Runner.IsActive(jobId), $"at {stage}");

    private Task UntilCallsAsync(int count) => UntilAsync(() => Task.FromResult(Calls()?.Count >= count), $"{count} claude call(s)");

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

    private static void Kill(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill(entireProcessTree: true);
            process.WaitForExit(10_000);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            // Already gone.
        }
    }

    // --- tests ----------------------------------------------------------------------------------

    [Fact]
    public async Task Killed_during_a_hang_run_the_run_ends_crashed_and_restarts_once_then_a_second_crash_is_needs_human()
    {
        Scenarios(Hang, Hang);
        var setup = await NewSetupAsync();
        var job = await JobAtAsync(setup, AddTicket("T1"), JobStage.Build);

        // First start: the recovery starts the builder of the job at build, which hangs; jidota dies during it.
        var first = await StartAsync(setup.Database);
        await UntilCallsAsync(1);
        await UntilAsync(async () => (await RunsAsync(setup.Database)).Count == 1, "builder row written");
        await KillAsync(first, Calls()![0].ProcessId);
        var orphan = Assert.Single(await RunsAsync(setup.Database));
        Assert.Equal(RunEndStatus.Running, orphan.EndStatus);

        // Second start: that run had no process: crashed, no cost; the builder starts again, attempt 2, and hangs; jidota dies again.
        var second = await StartAsync(setup.Database);
        await UntilCallsAsync(2);
        await UntilAsync(async () => (await RunsAsync(setup.Database)).Count == 2, "second builder row written");
        var runs = await RunsAsync(setup.Database);
        Assert.Equal((RunEndStatus.Crashed, 1), (runs[0].EndStatus, runs[0].Attempt));
        Assert.NotNull(runs[0].EndedAt);
        Assert.Null(runs[0].TotalCostUsd);
        Assert.Equal(("builder", 0, 2, RunEndStatus.Running), (runs[1].Agent, runs[1].Round, runs[1].Attempt, runs[1].EndStatus));
        Assert.Equal(JobStage.Build, (await JobAsync(setup.Database, job.Id))!.Stage);
        await KillAsync(second, Calls()![1].ProcessId);

        // Third start: the second crash of the step sends the job to needs-human; no third run.
        var third = await StartAsync(setup.Database);
        await UntilStageAsync(setup.Database, third, job.Id, JobStage.NeedsHuman);
        var after = (await JobAsync(setup.Database, job.Id))!;
        Assert.Equal("builder: run ended crashed after one restart", after.Reason);
        Assert.Equal(ProjectStatus.NeedsHuman, _project.StatusOf(job.TicketUrl));
        Assert.All(await RunsAsync(setup.Database), r => Assert.Equal(RunEndStatus.Crashed, r.EndStatus));
        Assert.Equal(2, (await RunsAsync(setup.Database)).Count);
        Assert.Equal(2, Calls()!.Count);
    }

    [Fact]
    public async Task A_job_committed_at_review_with_no_run_starts_its_reviewers_on_start()
    {
        Scenarios(Review("security", "PASS"), Review("code", "PASS"), Approver("APPROVE"));
        var setup = await NewSetupAsync();
        var job = await JobAtAsync(setup, AddTicket("T1"), JobStage.Review, round: 1);

        var instance = await StartAsync(setup.Database);
        await UntilStageAsync(setup.Database, instance, job.Id, JobStage.Pr);

        var runs = await RunsAsync(setup.Database);
        Assert.Equal(["code-reviewer", "security-reviewer"], runs.Take(2).Select(r => r.Agent).Order());
        Assert.Equal(("approver", 1), (runs[2].Agent, runs[2].Round));
        Assert.All(runs, r => Assert.Equal((1, RunEndStatus.Finished), (r.Round, r.EndStatus)));
        Assert.Single(_pullRequests.Created);
        Assert.Equal(ProjectStatus.InReview, _project.StatusOf(job.TicketUrl));
    }

    [Fact]
    public async Task Drain_stop_lets_the_run_finish_starts_no_next_run_nor_job_exits_and_the_next_start_carries_on()
    {
        // A builder whose 15 lines take about 3 s: the stop comes while it runs.
        Scenarios(Builder(lineDelayMs: 200), Review("security", "PASS"), Review("code", "PASS"), Approver("APPROVE"));
        var setup = await NewSetupAsync();
        var job = await JobAtAsync(setup, AddTicket("T1"), JobStage.Build);
        var waiting = AddTicket("T2");

        var first = await StartAsync(setup.Database);
        await UntilCallsAsync(1);
        var drain = first.Drain.DrainAsync();

        // No new job starts during the drain.
        Assert.True(first.Drain.IsDraining);
        Assert.IsType<SchedulerDecision.Stopping>(await first.Scheduler.StartAsync(waiting, [.. _project.Items]));

        // The run reaches finished; the job is committed at review; no reviewer starts; the host exits.
        await drain.WaitAsync(TimeSpan.FromSeconds(60));
        await first.Host.WaitForShutdownAsync().WaitAsync(TimeSpan.FromSeconds(60));
        var run = Assert.Single(await RunsAsync(setup.Database));
        Assert.Equal(("builder", RunEndStatus.Finished), (run.Agent, run.EndStatus));
        var stopped = (await JobAsync(setup.Database, job.Id))!;
        Assert.Equal((JobStage.Review, 1), (stopped.Stage, stopped.Round));
        Assert.Single(Calls()!);
        Assert.False(first.Runner.IsActive(job.Id));
        await using (var db = setup.Database.CreateContext())
            Assert.Equal(1, await db.Jobs.CountAsync());

        // Next start: the job continues at its next stage, the review of round 1.
        var second = await StartAsync(setup.Database);
        await UntilStageAsync(setup.Database, second, job.Id, JobStage.Pr);
        var runs = await RunsAsync(setup.Database);
        Assert.Equal(["builder", "code-reviewer", "security-reviewer", "approver"], [runs[0].Agent, .. runs.Skip(1).Take(2).Select(r => r.Agent).Order(), runs[3].Agent]);
        Assert.All(runs, r => Assert.Equal(RunEndStatus.Finished, r.EndStatus));
    }

    [Fact]
    public async Task A_second_serve_against_the_same_database_refuses_to_start()
    {
        var setup = await NewSetupAsync();
        var first = await StartAsync(setup.Database);

        var refused = await Assert.ThrowsAsync<InstanceStartException>(() => StartAsync(setup.Database));
        Assert.Equal("another jidota instance is running", refused.Message);

        // Once the first has stopped, a new one starts.
        await first.Drain.DrainAsync();
        await first.Host.WaitForShutdownAsync().WaitAsync(TimeSpan.FromSeconds(60));
        var next = await StartAsync(setup.Database);
        await next.Drain.DrainAsync();
    }

    [Fact]
    public async Task A_database_behind_its_migrations_is_refused()
    {
        var setup = await NewSetupAsync(migrate: false);

        var refused = await Assert.ThrowsAsync<InstanceStartException>(() => StartAsync(setup.Database));
        Assert.Contains("run `jidota init` to apply them", refused.Message);
    }

    [Fact]
    public async Task On_start_a_ticket_whose_Status_differs_from_its_job_is_written_again()
    {
        var setup = await NewSetupAsync();
        var job = await JobAtAsync(setup, AddTicket("T1"), JobStage.NeedsHuman, reason: "approver escalated");
        Assert.Equal(ProjectStatus.NeedsHuman, _project.StatusOf(job.TicketUrl));
        // Changed by hand while jidota was stopped.
        lock (_project.Items)
        {
            var index = _project.Items.FindIndex(i => i.Content.Url == job.TicketUrl);
            _project.Items[index] = _project.Items[index] with { Status = ProjectStatus.Ready };
        }

        var instance = await StartAsync(setup.Database);

        Assert.Equal(ProjectStatus.NeedsHuman, _project.StatusOf(job.TicketUrl));
        // A job at needs-human waits for a human: nothing runs.
        Assert.False(instance.Runner.IsActive(job.Id));
        Assert.Empty(await RunsAsync(setup.Database));
        Assert.Equal(JobStage.NeedsHuman, (await JobAsync(setup.Database, job.Id))!.Stage);
    }

    [Fact]
    public async Task A_job_left_at_created_is_created_again_from_the_Project_and_its_builder_starts()
    {
        Scenarios(Builder(), Review("security", "PASS"), Review("code", "PASS"), Approver("APPROVE"));
        var setup = await NewSetupAsync();
        var ticket = AddTicket("T1");
        // jidota died after the job was committed at created, before its worktree was filled and spec.md written.
        var eligible = Assert.IsType<SchedulerDecision.Eligible>(SchedulerRules.Evaluate(ticket, true, [.. _project.Items], [], 3));
        var prepared = Assert.IsType<JobCreationOutcome.Prepared>(await setup.Creation.PrepareAsync(eligible.Request));
        JobCreationOutcome created = prepared;
        await setup.Database.InTransactionAsync(async (db, ct) => created = await setup.Creation.CreateAsync(db, prepared.Job, ct));
        var job = Assert.IsType<JobCreationOutcome.Created>(created).Job;
        Assert.False(File.Exists(Path.Combine(JobFiles.JobFolder(_paths, job.Id), JobFiles.SpecFile)));

        var instance = await StartAsync(setup.Database);
        await UntilStageAsync(setup.Database, instance, job.Id, JobStage.Pr);

        Assert.True(File.Exists(Path.Combine(JobFiles.JobFolder(_paths, job.Id), JobFiles.SpecFile)));
        Assert.Contains("The T1 body.", File.ReadAllText(Path.Combine(JobFiles.JobFolder(_paths, job.Id), JobFiles.SpecFile)));
        Assert.Equal("builder", (await RunsAsync(setup.Database))[0].Agent);
    }

    [Fact]
    public async Task An_escalated_job_left_at_pr_before_its_delivery_is_delivered_then_goes_to_needs_human()
    {
        Scenarios(Builder());
        var setup = await NewSetupAsync();
        var job = await JobAtAsync(setup, AddTicket("T1"), JobStage.Build);
        // A commit on the branch, as the builder leaves it; then the approver escalated and jidota died before the delivery.
        await new AgentLauncher(_paths, _config, setup.Database, new NoSecrets(), setup.Git, new ProcessRunner(NullLogger<ProcessRunner>.Instance),
            new AgentLauncherOptions
            {
                ClaudeExecutable = FakeClaudeTests.Executable,
                Environment = new Dictionary<string, string?> { ["FAKE_CLAUDE_SCENARIO"] = _scenario, ["CLAUDE_CODE_OAUTH_TOKEN"] = null },
            }, NullLogger<AgentLauncher>.Instance).RunAsync(job, new AgentStep.Build());
        await setup.Status.TransitionAsync(new JobTransition { JobId = job.Id, To = JobStage.Pr, Reason = "the API choice needs a human" });

        var instance = await StartAsync(setup.Database);

        var created = Assert.Single(_pullRequests.Created);
        Assert.Contains("Escalated: a human decides.", created.Body);
        var after = (await JobAsync(setup.Database, job.Id))!;
        Assert.Equal((JobStage.NeedsHuman, "the API choice needs a human"), (after.Stage, after.Reason));
        Assert.Equal(ProjectStatus.NeedsHuman, _project.StatusOf(job.TicketUrl));
        Assert.False(instance.Runner.IsActive(job.Id));

        // A later start does not deliver again: the job waits for a human.
        await instance.Drain.DrainAsync();
        await instance.Host.WaitForShutdownAsync().WaitAsync(TimeSpan.FromSeconds(60));
        await StartAsync(setup.Database);
        Assert.Single(_pullRequests.Created);
        Assert.Empty(_pullRequests.Updated);
    }

    [Fact]
    public async Task A_job_at_pr_whose_PR_is_delivered_is_not_delivered_again()
    {
        Scenarios(Builder(), Review("security", "PASS"), Review("code", "PASS"), Approver("APPROVE"));
        var setup = await NewSetupAsync();
        var job = await JobAtAsync(setup, AddTicket("T1"), JobStage.Build);
        var first = await StartAsync(setup.Database);
        await UntilStageAsync(setup.Database, first, job.Id, JobStage.Pr);
        Assert.Single(_pullRequests.Created);
        await first.Drain.DrainAsync();
        await first.Host.WaitForShutdownAsync().WaitAsync(TimeSpan.FromSeconds(60));

        await StartAsync(setup.Database);

        Assert.Single(_pullRequests.Created);
        Assert.Empty(_pullRequests.Updated);
        Assert.Equal(JobStage.Pr, (await JobAsync(setup.Database, job.Id))!.Stage);
    }
}
