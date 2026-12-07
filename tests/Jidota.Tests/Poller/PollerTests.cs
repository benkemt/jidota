using Jidota.Data;
using Jidota.Hosts;
using Jidota.Jobs;
using Jidota.Poller;
using Jidota.Recording;
using Jidota.Tests.Data;
using Jidota.Tests.Hosts;
using Jidota.Tests.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Tests.Poller;

/// <summary>A clock moved by hand: its timers fire when <see cref="Advance"/> passes their due time.</summary>
internal sealed class ManualClock : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<Timer> _timers = [];
    private DateTimeOffset _now = new(2026, 12, 7, 8, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
            return _now;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        lock (_gate)
            _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        var due = new List<Timer>();
        lock (_gate)
        {
            _now += by;
            foreach (var timer in _timers)
            {
                if (timer.Due is not { } at || at > _now)
                    continue;
                due.Add(timer);
                // One tick per Advance is enough for a PeriodicTimer: it keeps a single pending tick.
                timer.Due = timer.Period > TimeSpan.Zero ? _now + timer.Period - TimeSpan.FromTicks((_now - at).Ticks % timer.Period.Ticks) : null;
            }
        }
        foreach (var timer in due)
            timer.Fire();
    }

    private sealed class Timer(ManualClock clock, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? Due { get; set; }

        public TimeSpan Period { get; private set; }

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
                Period = period == Timeout.InfiniteTimeSpan ? TimeSpan.Zero : period;
            }
            return true;
        }

        public void Dispose()
        {
            lock (clock._gate)
                clock._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

// Ticket 27: the poll of the Project, against a real PostgreSQL (Testcontainers), real git on a bare origin, the Project
// and the PR hosts in memory (FakeProject, FakeAzureDevOps) and an injected clock.
[Trait("Category", "Integration")]
public sealed class PollerTests : IClassFixture<PostgresFixture>, IDisposable
{
    private const string GitHubRepo = "https://github.com/owner/repo";
    private const string AdoRepo = "https://dev.azure.com/org/proj/_git/repo";

    private readonly PostgresFixture _postgres;
    private readonly string _root = Directory.CreateTempSubdirectory("jidota-poller-").FullName;
    private readonly string _codeRepo;
    private readonly JidotaPaths _paths;
    private readonly GitHost _git;
    private readonly FakeProject _github = new();
    private readonly FakeAzureDevOps _azureDevOps = new();
    private readonly ListLogger<ProjectPoller> _pollLog = new();
    private readonly ListLogger<StatusWriter> _statusLog = new();
    private readonly ManualClock _clock = new();

    public PollerTests(PostgresFixture postgres)
    {
        _postgres = postgres;
        _paths = new JidotaPaths(Path.Combine(_root, "data"));
        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);
        var retry = new CliRetry(runner, NullLogger<CliRetry>.Instance, new CliRetryOptions { BaseDelay = TimeSpan.FromMilliseconds(10) });
        _git = new GitHost(runner, retry, new GitFolders(_paths.DefaultClonesFolder, _paths.WorktreesFolder));
        _codeRepo = TestOrigin.Create(_root, "repo");
        _github.Items.Add(SchedulerBoard.Spec());
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal); // git writes its objects read-only
        Directory.Delete(_root, recursive: true);
    }

    private static JidotaConfig Config => new()
    {
        Project = "owner/2", IssuesRepository = "owner/specs",
        Postgres = new PostgresConnection { Host = "127.0.0.1", Port = 5433, Database = "jidota", User = "jidota" },
    };

    private async Task<(JidotaDatabase Database, ProjectPoller Poller)> SetUpAsync()
    {
        var database = new JidotaDatabase(await _postgres.NewDatabaseAsync(), SecretSet.Empty);
        await database.MigrateAsync();
        var project = new GitHubProject("owner", 2);
        var status = new StatusWriter(_github, project, database, _statusLog);
        var creation = new JobCreation(_git, database, status, _paths, NullLogger<JobCreation>.Instance);
        var scheduler = new Scheduler(creation, _github, database, status, Config, NullLogger<Scheduler>.Instance);
        return (database, new ProjectPoller(_github, _azureDevOps, project, scheduler, status, database, _pollLog, _clock));
    }

    /// <summary>A job at <paramref name="stage"/> for ticket T&lt;n&gt; of the spec, with its PR (number 17) when at pr.</summary>
    private static async Task<Job> SeedJobAsync(JidotaDatabase database, string ticketId, JobStage stage, string codeRepo = GitHubRepo,
        string? pendingStatus = null)
    {
        var url = SchedulerBoard.Url(50 + int.Parse(ticketId[1..]));
        var id = $"00{ticketId[1..]}-{ticketId.ToLowerInvariant()}-do-{ticketId.ToLowerInvariant()}";
        var job = new Job
        {
            Id = id, TicketUrl = url, TicketId = ticketId, Title = $"Do {ticketId}", SpecUrl = SchedulerBoard.SpecUrl, SpecTitle = "The spec",
            CodeRepository = codeRepo, StartBranch = "main", Branch = JobNaming.Branch(id), Worktree = Path.Combine(Path.GetTempPath(), id),
            Stage = stage, PendingStatus = pendingStatus, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        };
        await using var db = database.CreateContext();
        db.Jobs.Add(job);
        if (stage == JobStage.Pr)
            db.PullRequests.Add(new PullRequestRecord
            {
                JobId = id,
                Host = codeRepo == AdoRepo ? PullRequestHost.AzureDevOps : PullRequestHost.GitHub,
                Number = 17,
                Url = codeRepo == AdoRepo ? $"{AdoRepo}/pullrequest/17" : $"{GitHubRepo}/pull/17",
            });
        await db.SaveChangesAsync();
        return job;
    }

    private static async Task<Job> JobAsync(JidotaDatabase database, string id)
    {
        await using var db = database.CreateContext();
        return await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == id);
    }

    private static async Task<List<Job>> JobsAsync(JidotaDatabase database)
    {
        await using var db = database.CreateContext();
        return await db.Jobs.AsNoTracking().OrderBy(j => j.Id).ToListAsync();
    }

    private static async Task<PullRequestRecord> PullRequestAsync(JidotaDatabase database, string jobId)
    {
        await using var db = database.CreateContext();
        return await db.PullRequests.AsNoTracking().SingleAsync(p => p.JobId == jobId);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var waited = 0; !condition(); waited += 20)
        {
            Assert.True(waited < 30_000, "timed out");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Two_polls_5_minutes_apart_a_ticket_set_to_Ready_between_them_starts_at_the_second()
    {
        var (database, poller) = await SetUpAsync();
        _github.Items.Add(SchedulerBoard.Ticket("T1", ProjectStatus.Todo, codeRepo: _codeRepo));
        var service = new PollerService(poller, Config, NullLogger<PollerService>.Instance, _clock);

        await service.StartAsync(CancellationToken.None);
        try
        {
            await UntilAsync(() => service.Polls == 1);
            Assert.Empty(await JobsAsync(database));

            lock (_github.Items)
                _github.Items[1] = _github.Items[1] with { Status = ProjectStatus.Ready };
            _clock.Advance(TimeSpan.FromMinutes(4));
            await Task.Delay(300);
            Assert.Equal(1, service.Polls);

            _clock.Advance(TimeSpan.FromMinutes(1));
            await UntilAsync(() => service.Polls == 2);
            Assert.Equal(1, service.LastPoll!.JobsStarted);
            Assert.Equal(_clock.GetUtcNow(), service.LastPoll.At);
            var job = Assert.Single(await JobsAsync(database));
            Assert.Equal(JobStage.Build, job.Stage);
            Assert.Equal(ProjectStatus.InProgress, _github.StatusOf(SchedulerBoard.Url(51)));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task PR_merged_job_done_merge_commit_stored_Status_Done_and_spec_Done_with_its_last_ticket()
    {
        var (database, poller) = await SetUpAsync();
        _github.Items[0] = SchedulerBoard.Spec(ProjectStatus.InProgress);
        _github.Items.Add(SchedulerBoard.Ticket("T1", ProjectStatus.Done));
        _github.Items.Add(SchedulerBoard.Ticket("T2", ProjectStatus.InReview));
        var job = await SeedJobAsync(database, "T2", JobStage.Pr);
        _github.PullRequestStates[("owner/repo", 17)] = new PullRequestStatus(PullRequestState.Merged, "abc123def");

        var result = await poller.PollAsync();

        Assert.Equal(1, result.Merged);
        var done = await JobAsync(database, job.Id);
        Assert.Equal((JobStage.Done, JobOutcome.Done, (string?)null), (done.Stage, done.Outcome, done.PendingStatus));
        var pr = await PullRequestAsync(database, job.Id);
        Assert.Equal((PullRequestState.Merged, "abc123def"), (pr.State, pr.MergeCommit));
        Assert.Equal(ProjectStatus.Done, _github.StatusOf(SchedulerBoard.Url(52)));
        Assert.Equal(ProjectStatus.Done, _github.StatusOf(SchedulerBoard.SpecUrl));
    }

    [Fact]
    public async Task PR_merged_with_another_ticket_not_Done_leaves_the_spec_In_Progress_and_the_dependent_starts_at_the_next_poll()
    {
        var (database, poller) = await SetUpAsync();
        _github.Items[0] = SchedulerBoard.Spec(ProjectStatus.InProgress);
        _github.Items.Add(SchedulerBoard.Ticket("T1", ProjectStatus.InReview, codeRepo: _codeRepo));
        _github.Items.Add(SchedulerBoard.Ticket("T2", ProjectStatus.Ready, codeRepo: _codeRepo, dependsOn: ["T1"]));
        var job = await SeedJobAsync(database, "T1", JobStage.Pr, codeRepo: _codeRepo);
        _github.PullRequestStates[("owner/repo", 17)] = new PullRequestStatus(PullRequestState.Merged, "abc123def");

        var first = await poller.PollAsync();

        Assert.Equal((0, 1), (first.JobsStarted, first.Merged));
        Assert.Equal(JobStage.Done, (await JobAsync(database, job.Id)).Stage);
        Assert.Equal(ProjectStatus.InProgress, _github.StatusOf(SchedulerBoard.SpecUrl));
        Assert.Equal(ProjectStatus.Ready, _github.StatusOf(SchedulerBoard.Url(52)));

        var second = await poller.PollAsync();

        Assert.Equal(1, second.JobsStarted);
        Assert.Contains(await JobsAsync(database), j => j.TicketId == "T2" && j.Stage == JobStage.Build);
    }

    [Fact]
    public async Task PR_closed_without_merge_job_needs_human_with_the_reason()
    {
        var (database, poller) = await SetUpAsync();
        _github.Items.Add(SchedulerBoard.Ticket("T1", ProjectStatus.InReview));
        var job = await SeedJobAsync(database, "T1", JobStage.Pr, codeRepo: AdoRepo);
        _azureDevOps.States[17] = new PullRequestStatus(PullRequestState.Closed, null);

        var result = await poller.PollAsync();

        Assert.Equal(1, result.Closed);
        var needsHuman = await JobAsync(database, job.Id);
        Assert.Equal((JobStage.NeedsHuman, "PR closed without merge", JobOutcome.NeedsHuman), (needsHuman.Stage, needsHuman.Reason, needsHuman.Outcome));
        Assert.Equal(PullRequestState.Closed, (await PullRequestAsync(database, job.Id)).State);
        Assert.Equal(ProjectStatus.NeedsHuman, _github.StatusOf(SchedulerBoard.Url(51)));
    }

    [Fact]
    public async Task PR_open_changes_nothing()
    {
        var (database, poller) = await SetUpAsync();
        _github.Items.Add(SchedulerBoard.Ticket("T1", ProjectStatus.InReview));
        var job = await SeedJobAsync(database, "T1", JobStage.Pr);

        var result = await poller.PollAsync();

        Assert.Equal((0, 0), (result.Merged, result.Closed));
        Assert.Equal(JobStage.Pr, (await JobAsync(database, job.Id)).Stage);
        Assert.Empty(_github.Writes);
    }

    [Fact]
    public async Task Status_changed_by_hand_to_Todo_on_a_running_job_is_put_back_to_In_Progress_with_a_Warning()
    {
        var (database, poller) = await SetUpAsync();
        _github.Items.Add(SchedulerBoard.Ticket("T1", ProjectStatus.Todo));
        await SeedJobAsync(database, "T1", JobStage.Build);

        var result = await poller.PollAsync();

        Assert.Equal(1, result.Restored);
        Assert.Equal(ProjectStatus.InProgress, _github.StatusOf(SchedulerBoard.Url(51)));
        Assert.Contains(_statusLog.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains(SchedulerBoard.Url(51))
                                                 && e.Message.Contains("Todo") && e.Message.Contains("put back to In Progress"));
    }

    [Fact]
    public async Task A_ticket_set_to_Ready_while_its_job_is_open_is_put_back_and_not_started_again()
    {
        var (database, poller) = await SetUpAsync();
        _github.Items.Add(SchedulerBoard.Ticket("T1", ProjectStatus.Ready, codeRepo: _codeRepo));
        await SeedJobAsync(database, "T1", JobStage.NeedsHuman, codeRepo: _codeRepo);

        var result = await poller.PollAsync();

        Assert.Equal((0, 1), (result.JobsStarted, result.Restored));
        Assert.Single(await JobsAsync(database));
        Assert.Equal(ProjectStatus.NeedsHuman, _github.StatusOf(SchedulerBoard.Url(51)));
    }

    [Fact]
    public async Task A_Status_left_pending_is_written_at_the_poll()
    {
        var (database, poller) = await SetUpAsync();
        _github.Items.Add(SchedulerBoard.Ticket("T1", ProjectStatus.InProgress));
        var job = await SeedJobAsync(database, "T1", JobStage.Pr, pendingStatus: ProjectStatus.InReview);

        var result = await poller.PollAsync();

        Assert.Equal((1, 0), (result.PendingWritten, result.Restored));
        Assert.Equal(ProjectStatus.InReview, _github.StatusOf(SchedulerBoard.Url(51)));
        Assert.Null((await JobAsync(database, job.Id)).PendingStatus);
    }

    [Fact]
    public async Task The_Project_read_failing_3_times_skips_the_poll_with_no_state_change_and_the_next_poll_recovers()
    {
        var (database, poller) = await SetUpAsync();
        _github.Items.Add(SchedulerBoard.Ticket("T1", ProjectStatus.Ready, codeRepo: _codeRepo));
        _github.Items.Add(SchedulerBoard.Ticket("T2", ProjectStatus.Todo));
        // In another repository: a job with no touches holds the whole of its own.
        await SeedJobAsync(database, "T2", JobStage.Build, codeRepo: AdoRepo);
        // The first read goes through the real gh host: three 502 in a row, the retries of ticket 07 used up.
        var gh = new FakeCli();
        gh.Fail("project item-list", "gh: Bad Gateway (HTTP 502)", times: 3);
        var viaCli = new GitHubHost(new CliRetry(gh, NullLogger<CliRetry>.Instance, new CliRetryOptions { BaseDelay = TimeSpan.FromMilliseconds(1) }),
            SecretSet.Empty);
        var reads = 0;
        _github.BeforeRead = async () =>
        {
            if (reads++ == 0)
                await viaCli.ItemsAsync(new GitHubProject("owner", 2));
        };

        var skipped = await poller.PollAsync();

        Assert.True(skipped.Skipped);
        Assert.Equal(3, gh.Calls.Count(c => string.Join(' ', c.Arguments).StartsWith("project item-list", StringComparison.Ordinal)));
        Assert.Empty(_github.Writes);
        Assert.Equal([("002-t2-do-t2", JobStage.Build)], (await JobsAsync(database)).Select(j => (j.Id, j.Stage)));
        Assert.Contains(_pollLog.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("Poll skipped"));

        var next = await poller.PollAsync();

        Assert.False(next.Skipped);
        Assert.Equal((1, 1), (next.JobsStarted, next.Restored));
        Assert.Equal(ProjectStatus.InProgress, _github.StatusOf(SchedulerBoard.Url(51)));
        Assert.Equal(ProjectStatus.InProgress, _github.StatusOf(SchedulerBoard.Url(52)));
        Assert.Contains(_pollLog.Entries, e => e.Level == LogLevel.Information && e.Message == "Poll done: 2 tickets seen, 1 jobs started");
    }
}
